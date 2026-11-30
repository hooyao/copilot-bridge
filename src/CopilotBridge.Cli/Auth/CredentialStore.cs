using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CopilotBridge.Cli.Models;
using CopilotBridge.Cli.Models.GitHub;

namespace CopilotBridge.Cli.Auth;

/// <summary>
/// Low-level persistence for the single versioned credential file. A null protector
/// explicitly selects plaintext JSON; all other stores use the supplied encryption.
/// Only CredentialService consumes this type at runtime.
/// </summary>
internal sealed class CredentialStore
{
    private const string FileName = "github_credentials.dat";
    private const string LegacyVersionedFileName = "github_credentials.v2.dat";
    private const string LegacyRawFileName = "github_token.dat";
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(15);

    private readonly ITokenProtector? _protector;
    private readonly Action<string>? _diagnostic;
    private readonly Action<string>? _beforeCommit;
    private readonly Action<string>? _beforeMigrationVerification;
    private readonly Action<string>? _beforeLegacyDelete;

    public CredentialStore(
        string directory,
        ITokenProtector? protector,
        Action<string>? diagnostic = null,
        Action<string>? beforeCommit = null,
        Action<string>? beforeMigrationVerification = null,
        Action<string>? beforeLegacyDelete = null)
    {
        FilePath = Path.Combine(directory, FileName);
        LegacyVersionedPath = Path.Combine(directory, LegacyVersionedFileName);
        LegacyRawPath = Path.Combine(directory, LegacyRawFileName);
        _protector = protector;
        _diagnostic = diagnostic;
        _beforeCommit = beforeCommit;
        _beforeMigrationVerification = beforeMigrationVerification;
        _beforeLegacyDelete = beforeLegacyDelete;
    }

    public string FilePath { get; }
    public string LegacyVersionedPath { get; }
    public string LegacyRawPath { get; }
    public string LockPath => FilePath + ".lock";
    public string LegacyLockPath => LegacyVersionedPath + ".lock";

    public CredentialFileRecord? TryLoad()
    {
        if (!File.Exists(FilePath)) return null;
        byte[] plaintext;
        try
        {
            var blob = File.ReadAllBytes(FilePath);
            plaintext = _protector is null ? blob : _protector.Unprotect(blob);
        }
        catch (Exception ex) when (
            ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            throw UnreadableCredential(FileName);
        }

        CredentialFileRecord record;
        try
        {
            record = JsonSerializer.Deserialize(
                    plaintext, JsonContext.Default.CredentialFileRecord)
                ?? throw new JsonException("Credential payload is empty.");
        }
        catch (JsonException)
        {
            throw UnreadableCredential(FileName);
        }

        Validate(record);
        return record;
    }

    public CredentialFileRecord? LoadOrMigrate()
    {
        var current = TryLoad();
        if (current is not null && !LegacyFilesExist()) return current;

        // Encrypted legacy inputs are not converted into plaintext automatically.
        if (current is null && _protector is null && LegacyFilesExist())
            throw UnreadableCredential("Legacy credential files");

        using var mutationLock = AcquireLock(LockTimeout);
        using var legacyLock = AcquireLegacyLockIfRequired(LockTimeout);
        current = TryLoad();
        if (current is not null)
        {
            if (legacyLock is not null)
            {
                DeleteLegacyFiles();
                _diagnostic?.Invoke(
                    $"credential migration cleanup outcome=success version={current.Version} "
                    + "source=residual_legacy_files");
            }
            return current;
        }

        if (_protector is null && LegacyFilesExist())
            throw UnreadableCredential("Legacy credential files");

        // A fresh credential lifecycle has no historical writer to coordinate
        // with. Do not introduce the old v2 lock merely by checking login state.
        if (legacyLock is null) return null;

        var source = TryReadLegacyVersioned();
        var sourceFormat = "legacy_v2";
        if (source is null)
        {
            source = TryReadLegacyRaw();
            sourceFormat = "legacy_raw";
        }
        if (source is null) return null;

        var wroteNew = false;
        var verifiedCommit = false;
        try
        {
            WriteCore(source);
            wroteNew = true;
            _beforeMigrationVerification?.Invoke(FilePath);
            var verified = TryLoad()
                ?? throw new InvalidOperationException("Credential migration readback returned no record.");
            if (verified != source)
                throw new InvalidOperationException("Credential migration readback did not match the source record.");
            verifiedCommit = true;

            DeleteLegacyFiles();
            _diagnostic?.Invoke(
                $"credential migration outcome=success version={verified.Version} "
                + $"source={sourceFormat}");
            return verified;
        }
        catch
        {
            if (wroteNew && !verifiedCommit)
            {
                try { DeleteIfExists(FilePath); }
                catch { /* preserve the original migration failure */ }
            }
            throw;
        }
    }

    public void Save(CredentialFileRecord record)
    {
        Validate(record);
        using var mutationLock = AcquireLock(LockTimeout);
        using var legacyLock = AcquireLegacyLockIfRequired(LockTimeout);
        SaveWhileLocked(record);
        if (legacyLock is not null) DeleteLegacyFiles();
    }

    internal void SaveWhileLocked(CredentialFileRecord record)
    {
        Validate(record);
        WriteCore(record);
        var verified = TryLoad()
            ?? throw new InvalidOperationException("Credential commit readback returned no record.");
        if (verified != record)
            throw new InvalidOperationException("Credential commit readback did not match the written record.");
    }

    public void DeleteAll()
    {
        using var mutationLock = AcquireLock(LockTimeout);
        using var legacyLock = AcquireLegacyLockIfRequired(LockTimeout);
        DeleteIfExists(FilePath);
        if (legacyLock is not null)
        {
            DeleteIfExists(LegacyVersionedPath);
            DeleteIfExists(LegacyRawPath);
        }
        // Lock files intentionally remain at stable identities.
    }

    public async ValueTask<IAsyncDisposable> AcquireLockAsync(
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return new CredentialLock(OpenLock(LockPath)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (stopwatch.Elapsed >= timeout)
                    throw new TimeoutException("Timed out waiting for the credential mutation lock.", ex);
                await Task.Delay(TimeSpan.FromMilliseconds(25), ct).ConfigureAwait(false);
            }
        }
    }

    internal static bool IsCredentialArtifactName(string fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        return IsName(fileName, FileName)
            || IsName(fileName, LegacyVersionedFileName)
            || IsName(fileName, LegacyRawFileName)
            || IsName(fileName, FileName + ".lock")
            || IsName(fileName, LegacyVersionedFileName + ".lock")
            || IsAtomicTemporaryName(fileName, FileName)
            || IsAtomicTemporaryName(fileName, LegacyVersionedFileName)
            || IsAtomicTemporaryName(fileName, LegacyRawFileName);
    }

    private CredentialFileRecord? TryReadLegacyVersioned()
    {
        if (_protector is null || !File.Exists(LegacyVersionedPath)) return null;
        try
        {
            var plaintext = _protector.Unprotect(File.ReadAllBytes(LegacyVersionedPath));
            var old = JsonSerializer.Deserialize(
                plaintext, JsonContext.Default.GitHubCredentialRecord);
            if (old is null
                || old.FormatVersion != GitHubCredentialRecord.CurrentFormatVersion
                || string.IsNullOrWhiteSpace(old.AccessToken))
                return null;
            return FromLegacy(old);
        }
        catch (Exception ex) when (
            ex is CryptographicException
                or JsonException
                or IOException
                or UnauthorizedAccessException)
        {
            _diagnostic?.Invoke($"legacy v2 migration source unreadable type={ex.GetType().Name}");
            return null;
        }
    }

    private CredentialFileRecord? TryReadLegacyRaw()
    {
        if (_protector is null || !File.Exists(LegacyRawPath)) return null;
        try
        {
            var plaintext = _protector.Unprotect(File.ReadAllBytes(LegacyRawPath));
            var token = Encoding.UTF8.GetString(plaintext);
            if (string.IsNullOrWhiteSpace(token)) return null;
            return new CredentialFileRecord
            {
                Version = CredentialFileRecord.CopilotPluginVersion,
                AccessToken = token,
                CredentialId = Guid.NewGuid().ToString("N"),
                Generation = 0,
            };
        }
        catch (Exception ex) when (
            ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            _diagnostic?.Invoke($"legacy raw migration source unreadable type={ex.GetType().Name}");
            return null;
        }
    }

    private void WriteCore(CredentialFileRecord record)
    {
        Validate(record);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(
            record, JsonContext.Default.CredentialFileRecord);
        var blob = _protector is null ? plaintext : _protector.Protect(plaintext);
        WriteBlobAtomic(FilePath, blob, _beforeCommit);
    }

    private InvalidOperationException UnreadableCredential(string source) => new(
        $"{source} cannot be read with Authentication:EncryptCredentials="
        + (_protector is null ? "false (plaintext)" : "true (encrypted)")
        + ". The credential files were left unchanged. Run `copilot-bridge auth login` "
        + "to log in again and replace them using the selected storage mode.");

    private IDisposable AcquireLock(TimeSpan timeout)
        => AcquirePathLock(LockPath, timeout);

    /// <summary>
    /// The historical lock coordinates only installations that have observable
    /// legacy state. Once created it remains a permanent rendezvous point, but a
    /// fresh unified-only installation never creates it as a side effect of read,
    /// save, or logout.
    /// </summary>
    private IDisposable? AcquireLegacyLockIfRequired(TimeSpan timeout) =>
        LegacyFilesExist() || File.Exists(LegacyLockPath)
            ? AcquirePathLock(LegacyLockPath, timeout)
            : null;

    private static IDisposable AcquirePathLock(string lockPath, TimeSpan timeout)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockPath)!);
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try { return new CredentialLock(OpenLock(lockPath)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (stopwatch.Elapsed >= timeout)
                    throw new TimeoutException("Timed out waiting for the credential mutation lock.", ex);
                Thread.Sleep(TimeSpan.FromMilliseconds(25));
            }
        }
    }

    private static FileStream OpenLock(string lockPath) => new(
        lockPath,
        FileMode.OpenOrCreate,
        FileAccess.ReadWrite,
        FileShare.None,
        bufferSize: 1,
        FileOptions.None);

    private static CredentialFileRecord FromLegacy(GitHubCredentialRecord old) => new()
    {
        Version = CredentialFileRecord.CopilotPluginVersion,
        AccessToken = old.AccessToken,
        AccessTokenExpiresAt = old.AccessTokenExpiresAt,
        RefreshToken = old.RefreshToken,
        RefreshTokenExpiresAt = old.RefreshTokenExpiresAt,
        TokenType = old.TokenType,
        Scope = old.Scope,
        CredentialId = string.IsNullOrWhiteSpace(old.CredentialId)
            ? Guid.NewGuid().ToString("N")
            : old.CredentialId,
        Generation = old.Generation,
    };

    private static void Validate(CredentialFileRecord record)
    {
        if (record.Version is not (
                CredentialFileRecord.CopilotPluginVersion
                or CredentialFileRecord.GitHubCliOAuthVersion
                or CredentialFileRecord.CopilotPluginExplicitProviderVersion
                or CredentialFileRecord.CustomOAuthDirectVersion))
            throw new UnsupportedCredentialVersionException(record.Version);
        if (string.IsNullOrWhiteSpace(record.AccessToken))
            throw new InvalidOperationException("Credential has no access token.");
        if (record.Version == CredentialFileRecord.CopilotPluginExplicitProviderVersion
            && string.IsNullOrWhiteSpace(record.OAuthClientId))
            throw new InvalidOperationException(
                "Version 3 credential has no OAuth client id.");
        if (record.Version == CredentialFileRecord.CopilotPluginExplicitProviderVersion
            && !string.Equals(
                record.OAuthClientId,
                GitHubOAuthProvider.CopilotPluginClientId,
                StringComparison.Ordinal))
            throw new InvalidOperationException(
                "Version 3 credential has an unsupported OAuth client id.");
        if (record.Version == CredentialFileRecord.CustomOAuthDirectVersion
            && string.IsNullOrWhiteSpace(record.OAuthClientId))
            throw new InvalidOperationException(
                "Version 4 credential has no OAuth client id.");
    }

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path)) File.Delete(path);
    }

    private bool LegacyFilesExist() =>
        File.Exists(LegacyVersionedPath) || File.Exists(LegacyRawPath);

    private void DeleteLegacyFiles()
    {
        _beforeLegacyDelete?.Invoke(LegacyVersionedPath);
        DeleteIfExists(LegacyVersionedPath);
        _beforeLegacyDelete?.Invoke(LegacyRawPath);
        DeleteIfExists(LegacyRawPath);
    }

    private static bool IsName(string actual, string expected) =>
        string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsAtomicTemporaryName(string fileName, string persistedName) =>
        fileName.StartsWith("." + persistedName + ".", StringComparison.OrdinalIgnoreCase)
        && fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);

    internal static void WriteBlobAtomic(
        string path,
        byte[] blob,
        Action<string>? beforeCommit = null)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new InvalidOperationException("Credential path has no parent directory.");
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.WriteThrough,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(tempPath, options))
            {
                stream.Write(blob);
                stream.Flush(flushToDisk: true);
            }
            beforeCommit?.Invoke(path);
            File.Move(tempPath, path, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); }
            catch { /* best effort inside the credential directory */ }
        }
    }

    private sealed class CredentialLock(FileStream stream) : IDisposable, IAsyncDisposable
    {
        public void Dispose() => stream.Dispose();
        public ValueTask DisposeAsync() => stream.DisposeAsync();
    }
}

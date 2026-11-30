using System.Security.Cryptography;
using System.Text;
using CopilotBridge.Cli.Models.GitHub;

namespace CopilotBridge.Cli.Auth;

/// <summary>
/// Composes the process-default GitHub OAuth credential store. When enabled, the
/// encryption scheme is chosen per platform
/// at runtime:
/// <list type="bullet">
///   <item><b>Windows</b> — DPAPI (<see cref="WindowsDpapiTokenProtector"/>, CurrentUser scope).
///   The blob is bound to the current Windows user; Windows owns the key.</item>
///   <item><b>Linux / macOS</b> — AES-256-CBC + HMAC-SHA256 with a key derived from machine + user
///   identity (<see cref="DerivedKeyTokenProtector"/>), since DPAPI is Windows-only. Weaker than
///   DPAPI/Keychain; see <c>docs/token-storage.md</c>.</item>
/// </list>
/// <para>When encryption is disabled, no protector is created and the same record is
/// stored as plaintext JSON. The sole runtime authority is the versioned
/// <c>github_credentials.dat</c> beside the executable. CredentialService owns
/// migration, refresh, login, and cleanup.</para>
/// <para>
/// Platform dispatch lives entirely in <see cref="CreateProtector"/>: the DPAPI type is the only
/// Windows-attributed surface in the assembly, constructed only under an
/// <see cref="OperatingSystem.IsWindows"/> guard — so there is no assembly-wide
/// <c>[SupportedOSPlatform("windows")]</c> (which would re-break the non-Windows build).
/// </para>
/// </summary>
internal static class TokenStore
{
    // App-specific entropy mixed into the Windows DPAPI envelope. Acts as a salt so another app
    // running as the same user cannot decrypt our token even if it stole the file. (The non-Windows
    // protector has its own HKDF salt; this value is DPAPI-only.)
    private static readonly byte[] s_entropy = "copilot-bridge.github_token.v1"u8.ToArray();

    // Lazily-created so the OS dispatch and any machine-id probing happen once, on first use.
    private static readonly Lazy<ITokenProtector> s_protector = new(CreateProtector);

    internal static CredentialStore CreateUnifiedCredentialStore(
        Action<string>? diagnostic = null,
        bool encryptCredentials = true) =>
        new(AppContext.BaseDirectory, encryptCredentials ? s_protector.Value : null, diagnostic);

    private static ITokenProtector CreateProtector() =>
        OperatingSystem.IsWindows()
            ? new WindowsDpapiTokenProtector(s_entropy)
            : new DerivedKeyTokenProtector(new MachineKeyProvider());

    /// <summary>
    /// Non-destructive self-test of the active protector, for CI smoke on platforms we cannot build
    /// locally (Linux/macOS). Exercises the things only verifiable on the real OS — machine-id probing
    /// (<see cref="MachineKeyProvider"/>), the HKDF/AES/HMAC (or DPAPI) round-trip, and the Unix
    /// <c>0600</c> create-mode — all against a temp file, so the user's real token is never touched.
    /// Returns true on success; writes a human-readable line either way.
    /// </summary>
    public static bool RunSelfTest(TextWriter output)
    {
        var scheme = OperatingSystem.IsWindows() ? "DPAPI" : "AES-256-CBC+HMAC (machine-derived)";
        var tempPath = Path.Combine(Path.GetTempPath(), $"copilot-bridge.selftest.{Guid.NewGuid():N}.dat");
        try
        {
            var sample = Encoding.UTF8.GetBytes("self-test-token-中文-payload");

            // 1) Protect/Unprotect round-trip through the real protector (real machine-id on unix).
            var blob = s_protector.Value.Protect(sample);
            var recovered = s_protector.Value.Unprotect(blob);
            if (!recovered.AsSpan().SequenceEqual(sample))
            {
                output.WriteLine($"token-store self-test FAILED: round-trip mismatch ({scheme}).");
                return false;
            }

            // 2) Write via the real on-disk path (verifies UnixCreateMode 0600 doesn't throw).
            CredentialStore.WriteBlobAtomic(tempPath, blob);

            // 3) On unix, confirm the file really is 0600 (owner read/write only).
            if (!OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(tempPath);
                var expected = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if (mode != expected)
                {
                    output.WriteLine($"token-store self-test FAILED: expected file mode 0600, got {mode}.");
                    return false;
                }
            }

            // 4) Read the written file back through the same load path.
            var fromDisk = s_protector.Value.Unprotect(File.ReadAllBytes(tempPath));
            if (!fromDisk.AsSpan().SequenceEqual(sample))
            {
                output.WriteLine($"token-store self-test FAILED: on-disk round-trip mismatch ({scheme}).");
                return false;
            }

            output.WriteLine($"token-store self-test PASSED: {scheme}.");
            return true;
        }
        catch (Exception ex)
        {
            output.WriteLine($"token-store self-test FAILED: {ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { /* best effort */ }
        }
    }
}

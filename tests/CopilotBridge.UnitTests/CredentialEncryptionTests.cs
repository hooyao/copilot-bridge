using System.Net;
using System.Text;
using System.Text.Json;
using CopilotBridge.Cli.Auth;
using CopilotBridge.Cli.Copilot;
using CopilotBridge.Cli.Models.GitHub;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CopilotBridge.UnitTests;

/// <summary>
/// Contract: selected encryption controls bytes on disk, preserves the full record,
/// and never converts or overwrites unreadable credentials during a lookup.
/// </summary>
public sealed class CredentialEncryptionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "credential-encryption-contract-" + Guid.NewGuid().ToString("N"));
    private readonly ITokenProtector _protector = new DerivedKeyTokenProtector(new FixedKeyProvider());

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(4, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void Selected_mode_preserves_the_full_record_and_controls_at_rest_bytes(
        int version, bool encrypted)
    {
        var record = Record(version);
        var store = Store(encrypted);

        store.Save(record);

        var bytes = File.ReadAllBytes(store.FilePath);
        if (encrypted)
        {
            Assert.DoesNotContain(record.AccessToken, Encoding.UTF8.GetString(bytes));
            Assert.DoesNotContain(record.RefreshToken!, Encoding.UTF8.GetString(bytes));
            bytes = _protector.Unprotect(bytes);
        }
        AssertJsonRecord(bytes, record);
        Assert.Equal(record, Store(encrypted).LoadOrMigrate());
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(store.FilePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Mode_mismatch_requires_login_and_preserves_every_file(bool originallyEncrypted)
    {
        var writer = Store(originallyEncrypted);
        writer.Save(Record(4));
        var before = File.ReadAllBytes(writer.FilePath);
        var reader = Store(!originallyEncrypted);

        var error = Assert.Throws<InvalidOperationException>(() => reader.LoadOrMigrate());

        Assert.Contains("cannot be read", error.Message);
        Assert.Contains("Authentication:EncryptCredentials="
            + (!originallyEncrypted ? "true" : "false"), error.Message);
        Assert.Contains("auth login", error.Message);
        Assert.DoesNotContain("ghu_contract_secret", error.ToString());
        Assert.DoesNotContain("ghr_contract_secret", error.ToString());
        Assert.Equal(before, File.ReadAllBytes(writer.FilePath));
        Assert.Equal(Record(4), writer.TryLoad());
        Assert.False(File.Exists(writer.LegacyVersionedPath));
        Assert.False(File.Exists(writer.LegacyRawPath));
    }

    [Theory]
    [InlineData("github_credentials.v2.dat")]
    [InlineData("github_token.dat")]
    public void Plaintext_mode_requires_login_instead_of_migrating_legacy_encrypted_files(string fileName)
    {
        Directory.CreateDirectory(_root);
        var legacyPath = Path.Combine(_root, fileName);
        var original = _protector.Protect("legacy-secret"u8.ToArray());
        File.WriteAllBytes(legacyPath, original);
        var store = Store(false);

        var error = Assert.Throws<InvalidOperationException>(() => store.LoadOrMigrate());

        Assert.Contains("auth login", error.Message);
        Assert.Equal(original, File.ReadAllBytes(legacyPath));
        Assert.False(File.Exists(store.FilePath));
    }

    [Fact]
    public void Invalid_plaintext_json_reports_login_without_echoing_the_payload()
    {
        Directory.CreateDirectory(_root);
        var store = Store(false);
        var invalid = "{\"access_token\":\"ghu_contract_secret\",\"ghr_contract_secret\":oops}"u8.ToArray();
        File.WriteAllBytes(store.FilePath, invalid);

        var error = Assert.Throws<InvalidOperationException>(() => store.TryLoad());

        Assert.Contains("auth login", error.Message);
        Assert.DoesNotContain("ghu_contract_secret", error.ToString());
        Assert.DoesNotContain("ghr_contract_secret", error.ToString());
        Assert.Equal(invalid, File.ReadAllBytes(store.FilePath));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Explicit_login_replaces_a_mismatched_file_only_after_authorization(bool succeeds)
    {
        var encrypted = Store(true);
        encrypted.Save(Record(4));
        var original = File.ReadAllBytes(encrypted.FilePath);
        using var handler = new LoginHandler(succeeds, () =>
            Assert.Equal(original, File.ReadAllBytes(encrypted.FilePath)));
        using var http = new HttpClient(handler);
        var store = Store(false);
        using var credentials = new CredentialService(new SingleClientHttpClientFactory(http),
            store, TimeProvider.System, NullLogger<CredentialService>.Instance);

        if (!succeeds)
        {
            await Assert.ThrowsAsync<GitHubOAuthException>(async () => await credentials.LoginAsync());
            Assert.Equal(original, File.ReadAllBytes(store.FilePath));
            return;
        }

        var lease = await credentials.LoginAsync();
        using var document = JsonDocument.Parse(File.ReadAllBytes(store.FilePath));
        Assert.Equal("ghu_login_secret", document.RootElement.GetProperty("access_token").GetString());
        Assert.Equal("ghr_login_secret", document.RootElement.GetProperty("refresh_token").GetString());
        Assert.Equal(3, document.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(lease.AccessToken, (await credentials.GetUsableAsync()).AccessToken);
        Assert.NotNull(credentials.GetStatus());
    }

    [Fact]
    public async Task Plaintext_refresh_atomically_preserves_identity_and_rotates_both_tokens()
    {
        var now = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        var original = Record(4);
        var store = Store(false);
        store.Save(original);
        using var http = new HttpClient(new RefreshHandler());
        using var credentials = new CredentialService(new SingleClientHttpClientFactory(http),
            store, new FixedTimeProvider(now), NullLogger<CredentialService>.Instance);

        var lease = await credentials.GetUsableAsync();

        var expected = original with
        {
            AccessToken = "ghu_rotated_secret",
            RefreshToken = "ghr_rotated_secret",
            AccessTokenExpiresAt = now.AddSeconds(28800),
            RefreshTokenExpiresAt = now.AddSeconds(15811200),
            Generation = original.Generation + 1,
        };
        AssertJsonRecord(File.ReadAllBytes(store.FilePath), expected);
        Assert.Equal(expected.AccessToken, lease.AccessToken);
        Assert.Equal(expected, Store(false).TryLoad());
    }

    private CredentialStore Store(bool encrypted) => new(_root, encrypted ? _protector : null);

    private static CredentialFileRecord Record(int version) => new()
    {
        Version = version,
        AccessToken = "ghu_contract_secret",
        RefreshToken = "ghr_contract_secret",
        AccessTokenExpiresAt = DateTimeOffset.Parse("2030-01-01T00:00:00Z"),
        RefreshTokenExpiresAt = DateTimeOffset.Parse("2030-02-01T00:00:00Z"),
        OAuthClientId = version == 3 ? GitHubOAuthProvider.CopilotPluginClientId : "custom-app",
        TokenType = "bearer",
        Scope = "read:user",
        CredentialId = "contract-id",
        Generation = 7,
    };

    private static void AssertJsonRecord(byte[] bytes, CredentialFileRecord expected)
    {
        using var document = JsonDocument.Parse(bytes);
        var json = document.RootElement;
        Assert.Equal(expected.Version, json.GetProperty("version").GetInt32());
        Assert.Equal(expected.AccessToken, json.GetProperty("access_token").GetString());
        Assert.Equal(expected.RefreshToken, json.GetProperty("refresh_token").GetString());
        Assert.Equal(expected.AccessTokenExpiresAt, json.GetProperty("access_token_expires_at").GetDateTimeOffset());
        Assert.Equal(expected.RefreshTokenExpiresAt, json.GetProperty("refresh_token_expires_at").GetDateTimeOffset());
        Assert.Equal(expected.OAuthClientId, json.GetProperty("oauth_client_id").GetString());
        Assert.Equal(expected.TokenType, json.GetProperty("token_type").GetString());
        Assert.Equal(expected.Scope, json.GetProperty("scope").GetString());
        Assert.Equal(expected.CredentialId, json.GetProperty("credential_id").GetString());
        Assert.Equal(expected.Generation, json.GetProperty("generation").GetInt64());
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedKeyProvider : IMachineKeyProvider
    {
        public byte[] GetKeyMaterial() => "contract-machine-and-user-key"u8.ToArray();
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RefreshHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"access_token":"ghu_rotated_secret","refresh_token":"ghr_rotated_secret","expires_in":28800,"refresh_token_expires_in":15811200,"token_type":"bearer","scope":"read:user"}""",
                    Encoding.UTF8, "application/json"),
            });
    }

    private sealed class LoginHandler(bool succeeds, Action beforeResponse) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            beforeResponse();
            var response = request.RequestUri!.AbsolutePath.EndsWith("device/code")
                ? """{"device_code":"device-secret","user_code":"TEST-CODE","verification_uri":"https://github.com/login/device","expires_in":900,"interval":-1}"""
                : succeeds
                    ? """{"access_token":"ghu_login_secret","refresh_token":"ghr_login_secret","expires_in":28800,"refresh_token_expires_in":15811200,"token_type":"bearer","scope":"read:user"}"""
                    : """{"error":"access_denied"}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(response, Encoding.UTF8, "application/json"),
            });
        }
    }
}

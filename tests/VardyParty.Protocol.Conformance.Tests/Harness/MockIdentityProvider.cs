using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace VardyParty.Protocol.Conformance.Tests.Harness;

/// <summary>
/// Mock Identity Provider: an RSA signing key published as a JWKS file (the Server reads it
/// through <c>Auth0:OfflineJwksPath</c>), and bearer minting with any audience, role, issuer
/// or lifetime, including already-expired bearers.
/// </summary>
public sealed class MockIdentityProvider : IDisposable
{
    public const string Domain = "idp.example.invalid";
    public const string Issuer = "https://" + Domain + "/";
    public const string Audience = "https://api.example.invalid";
    public const string ViewerRole = "stream-viewer";

    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RsaSecurityKey _key;

    public MockIdentityProvider(string directory)
    {
        _key = new RsaSecurityKey(_rsa) { KeyId = "conformance-key-1" };
        Directory.CreateDirectory(directory);
        JwksPath = Path.Combine(directory, "jwks.json");
        var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(_rsa.ExportParameters(false)) { KeyId = _key.KeyId });
        jwk.Use = "sig";
        jwk.Alg = SecurityAlgorithms.RsaSha256;
        File.WriteAllText(JwksPath, JsonSerializer.Serialize(new
        {
            keys = new[] { new { kty = jwk.Kty, use = jwk.Use, kid = jwk.Kid, alg = jwk.Alg, n = jwk.N, e = jwk.E } }
        }));
    }

    public string JwksPath { get; }

    public string Mint(
        string subject = "viewer-1",
        TimeSpan? lifetime = null,
        string? audience = Audience,
        string issuer = Issuer,
        string[]? roles = null,
        bool foreignKey = false)
    {
        var now = DateTime.UtcNow;
        var life = lifetime ?? TimeSpan.FromHours(1);
        var notBefore = life < TimeSpan.Zero ? now + life - TimeSpan.FromMinutes(10) : now.AddMinutes(-1);
        var claims = new List<Claim> { new("sub", subject) };
        foreach (var role in roles ?? [ViewerRole])
        {
            claims.Add(new Claim("roles", role));
        }

        SecurityKey key = _key;
        if (foreignKey)
        {
            key = new RsaSecurityKey(RSA.Create(2048)) { KeyId = _key.KeyId };
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            Subject = new ClaimsIdentity(claims),
            NotBefore = notBefore,
            IssuedAt = notBefore,
            Expires = now + life,
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256)
        };
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(descriptor);
    }

    public void Dispose() => _rsa.Dispose();
}

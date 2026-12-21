using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Objects;
using LocalAIAgent.API.Api.Controllers.Serialization;
using LocalAIAgent.API.Infrastructure;
using LocalAIAgent.API.Infrastructure.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace LocalAIAgent.Tests.IntegrationTests;

public sealed class PasskeyLoginTests
{
    [Fact]
    public async Task PasskeyLoginCreatesSessionForCredentialOwner()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using CustomWebApplicationFactory factory = new() { Role = null, CreateSchema = false };
        using HttpClient client = CreateLoginClient(factory);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        UserContext db = scope.ServiceProvider.GetRequiredService<UserContext>();
        await db.Database.MigrateAsync(ct);
        Assert.False(db.Database.HasPendingModelChanges());

        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] credentialId = [9, 8, 7];
        byte[] userHandle = [6, 5, 4];
        db.Users.Add(new User { Id = 42, Username = "passkey-member", Fido2Id = userHandle });
        db.Fido2Credentials.Add(new Fido2Credential
        {
            Id = credentialId,
            CredentialName = "Test passkey",
            UserId = 42,
            UserFido2Id = userHandle,
            Type = PublicKeyCredentialType.PublicKey,
            PublicKey = new CredentialPublicKey(key, COSE.Algorithm.ES256).GetBytes(),
            AttestationFormat = "packed",
            AttestationType = "self",
            RegDate = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        using HttpResponseMessage anonymous = await client.GetAsync("/api/auth/current", ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // The Web UI submits the credential ID without a user handle.
        await SignInAsync(client, key, credentialId, userHandle: null, signCount: 1, ct);

        UserDto? current = await client.GetFromJsonAsync<UserDto>("/api/auth/current", ct);
        Assert.NotNull(current);
        Assert.Equal(42, current.Id);
        Assert.Equal("passkey-member", current.Username);
        Assert.Equal(AuthRoles.Member, current.Role);
        Fido2Credential stored = await db.Fido2Credentials.SingleAsync(ct);
        Assert.Equal(1u, stored.SignCount);
        Assert.Equal("self", stored.AttestationType);
    }

    [Fact]
    public async Task ExistingPasskeyCanSignInAfterMigration()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using CustomWebApplicationFactory factory = new() { Role = null, CreateSchema = false };
        using HttpClient client = CreateLoginClient(factory);
        await using AsyncServiceScope scope = factory.Services.CreateAsyncScope();
        UserContext db = scope.ServiceProvider.GetRequiredService<UserContext>();
        await db.Database.MigrateAsync("20260903115857_StoreDatasetCollectionInLlmSettings", ct);
        using ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] publicKey = new CredentialPublicKey(key, COSE.Algorithm.ES256).GetBytes();
        byte[] credentialId = [1, 2, 3];
        byte[] userHandle = [4, 5, 6];

        // Seed the previous schema directly so the current EF model cannot add missing columns.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Users (Id, Fido2Id, Username, PasswordHash, Role, IsDisabled)
            VALUES (1, {userHandle}, 'owner', '', 'Owner', 0);
            INSERT INTO Fido2Credentials
                (Id, UserId, UserFido2Id, CredentialName, RegDate, Type, PublicKey, SignCount,
                 IsBackupEligible, IsBackedUp, AaGuid, AttestationFormat, Transports)
            VALUES ({credentialId}, 1, {userHandle}, 'Existing passkey', '2026-09-10 12:00:00+00:00',
                    0, {publicKey}, 7, 0, 0, {Guid.Empty}, 'packed', '[]');
            """, ct);

        await db.Database.MigrateAsync(ct);

        Fido2Credential stored = await db.Fido2Credentials.AsNoTracking().SingleAsync(ct);
        Assert.Equal(credentialId, stored.Id);
        Assert.Equal(publicKey, stored.PublicKey);
        Assert.Equal(userHandle, stored.UserFido2Id);
        Assert.Equal(1, stored.UserId);
        Assert.Equal("packed", stored.AttestationFormat);
        Assert.Null(stored.AttestationType);
        Assert.Equal(7u, stored.SignCount);

        await SignInAsync(client, key, credentialId, userHandle, signCount: 8, ct);
        Assert.Equal(8u, await db.Fido2Credentials.Select(c => c.SignCount).SingleAsync(ct));
    }

    private static HttpClient CreateLoginClient(CustomWebApplicationFactory factory)
    {
        string origin = Assert.Single(factory.Services.GetRequiredService<IOptions<Fido2Configuration>>().Value.Origins);
        return factory.CreateClient(new() { BaseAddress = new Uri(origin), AllowAutoRedirect = false });
    }

    private static async Task SignInAsync(HttpClient client, ECDsa key, byte[] credentialId,
        byte[]? userHandle, uint signCount, CancellationToken ct)
    {
        using HttpResponseMessage options = await client.PostAsync("/api/auth/login/options", null, ct);
        options.EnsureSuccessStatusCode();
        JsonElement assertion = await options.Content.ReadFromJsonAsync<JsonElement>(ct);
        string challenge = assertion.GetProperty("challenge").GetString()!;
        string rpId = assertion.GetProperty("rpId").GetString()!;
        byte[] clientData = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "webauthn.get",
            challenge,
            origin = client.BaseAddress!.GetLeftPart(UriPartial.Authority),
        });
        AuthenticatorData authenticator = new(SHA256.HashData(Encoding.UTF8.GetBytes(rpId)),
            AuthenticatorFlags.UP | AuthenticatorFlags.UV, signCount, null, null);
        byte[] authData = authenticator.ToByteArray();
        byte[] signedData = [.. authData, .. SHA256.HashData(clientData)];
        byte[] signature = key.SignData(signedData, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        string id = Base64Url.EncodeToString(credentialId);
        using HttpResponseMessage login = await client.PostAsJsonAsync("/api/auth/login/complete", new
        {
            id,
            rawId = id,
            type = "public-key",
            clientExtensionResults = new { },
            response = new
            {
                authenticatorData = Base64Url.EncodeToString(authData),
                clientDataJSON = Base64Url.EncodeToString(clientData),
                signature = Base64Url.EncodeToString(signature),
                userHandle = userHandle is null ? null : Base64Url.EncodeToString(userHandle),
            },
        }, ct);
        login.EnsureSuccessStatusCode();
    }
}

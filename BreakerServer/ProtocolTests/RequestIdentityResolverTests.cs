using BreakerServer.Authentication;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BreakerServer.ProtocolTests;

public sealed class RequestIdentityResolverTests
{
    [Fact]
    public async Task AccountTokenSecret_ServersStartingTogether_ShareOneSecret()
    {
        // Two hosts creating account-token-secret.key at the same moment must end up with one secret, and nobody may
        // read it half-written (CI flake 2026-11-30: user/auth answered 500 when two test hosts raced on the file).
        // 50 rounds: a single one caught two hosts with different secrets only now and then (2026-12-07).
        for (var round = 0; round < 50; round++)
        {
            var dir = Directory.CreateTempSubdirectory("breaker-secret-").FullName;
            try
            {
                var environment = new FolderHostEnvironment(dir);
                var services = await Task.WhenAll(Enumerable.Range(0, 16)
                    .Select(_ => Task.Run(() => new AccountTokenService(environment))));

                Assert.Single(services.Select(x => x.TokenFor(76561199900000001)).Distinct());
                Assert.Equal(32, File.ReadAllBytes(Path.Combine(dir, AccountTokenService.SecretFileName)).Length);
                Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private sealed class FolderHostEnvironment(string root) : IHostEnvironment
    {
        public string ApplicationName { get; set; } = "ProtocolTests";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = root;
        public string EnvironmentName { get; set; } = "Test";
    }

    [Fact]
    public void NumericUserIdIsNotAcceptedAsIdentity()
    {
        var resolver = new RequestIdentityResolver(
            new AuthSessionRegistry(),
            NullLogger<RequestIdentityResolver>.Instance);

        Assert.Throws<InvalidDataException>(() => resolver.ResolveUserId(Body("12345")));
    }

    [Fact]
    public void ActiveSessionResolvesToItsOwner()
    {
        var sessions = new AuthSessionRegistry();
        var session = sessions.Create(12345, 7);
        var resolver = new RequestIdentityResolver(sessions, NullLogger<RequestIdentityResolver>.Instance);

        Assert.Equal(12345, resolver.ResolveUserId(Body(session.Session)));
    }

    [Fact]
    public void AccountTokenIsStablePerAccountAndSecretPerServer()
    {
        // The client ties play.dat to this id, so it must not change between logins.
        var secret = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var tokens = new AccountTokenService(secret);
        var again = new AccountTokenService(secret.ToArray());
        var otherServer = new AccountTokenService(Enumerable.Repeat((byte)9, 32).ToArray());

        Assert.Equal(tokens.TokenFor(76561199006065890), again.TokenFor(76561199006065890));
        Assert.NotEqual(tokens.TokenFor(76561199006065890), tokens.TokenFor(76561199006065891));
        Assert.NotEqual(tokens.TokenFor(76561199006065890), otherServer.TokenFor(76561199006065890));
        Assert.DoesNotContain("76561199006065890", tokens.TokenFor(76561199006065890));
    }

    [Fact]
    public void AccountTokenIsEighteenDigitsTheP2PSessionCanNumber()
    {
        // The client's P2P session (CSessionDiarkis) numbers each member by stoull(user id), and takes 0 for any id
        // with a non-digit (FUN_140546ed0, Ver.1.9.1.002). Hex ids made every member 0, so the host dropped the
        // non-host's session messages as its own echo and the join failed with 320001612 (run 20261130-142553).
        // The official ids were 18 ASCII digits (legacy CsmsCodec): use that, first digit non-zero.
        var tokens = new AccountTokenService(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray());
        var ids = Enumerable.Range(0, 200).Select(i => tokens.TokenFor(76561199900000000 + i)).ToArray();

        Assert.All(ids, id => Assert.Matches("^[1-9][0-9]{17}$", id));
        Assert.All(ids, id => Assert.True(ulong.Parse(id) > 0));
        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Fact]
    public void StableTokenResolvesToItsOwnerAfterEachLogin()
    {
        var sessions = new AuthSessionRegistry();
        var tokens = new AccountTokenService(Enumerable.Repeat((byte)1, 32).ToArray());
        var first = sessions.Create(12345, 1, tokens.TokenFor(12345));
        var second = sessions.Create(12345, 2, tokens.TokenFor(12345));
        var resolver = new RequestIdentityResolver(sessions, NullLogger<RequestIdentityResolver>.Instance);

        Assert.Equal(first.Session, second.Session);
        Assert.Equal(12345, resolver.ResolveUserId(Body(second.Session)));
    }

    private static object[] Body(string userId) =>
        [new Dictionary<string, object?> { ["userId"] = userId }, new List<object?>()];
}

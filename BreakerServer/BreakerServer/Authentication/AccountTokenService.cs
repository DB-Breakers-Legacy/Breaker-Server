using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BreakerServer.Authentication;

/// <summary>
/// The userId the client receives from user/auth and sends back in every request header.
///
/// It must stay the same for an account across logins: the client ties its local save (play.dat) to it,
/// and a different value at each login made the client discard the save and restart character creation
/// and the tutorial every time (live test 2026-11-10; ProjectTemporal's notes say the id "is checked by
/// save data"). It must also not be guessable from the public Steam ID, or anyone could act as anyone.
///
/// So it is HMAC-SHA256(server secret, Steam ID) rendered as 18 decimal digits (see TokenFor): stable per
/// account, secret per server. The secret is created once and kept next to the database.
/// </summary>
public sealed class AccountTokenService
{
    public const string SecretFileName = "account-token-secret.key";
    private readonly byte[] _secret;

    public AccountTokenService(IHostEnvironment environment)
        : this(LoadOrCreateSecret(Path.Combine(environment.ContentRootPath, SecretFileName)))
    {
    }

    public AccountTokenService(byte[] secret)
    {
        if (secret.Length < 32)
            throw new ArgumentException("The account token secret must be at least 32 bytes.", nameof(secret));
        _secret = secret;
    }

    // 18 ASCII digits, first non-zero, like the official ids (legacy CsmsCodec). The client's P2P session numbers
    // members by stoull(user id) and takes 0 for any non-digit id (FUN_140546ed0, Ver.1.9.1.002); 32-char hex ids made
    // every member 0, and the host dropped the other members' session messages as its own (2026-11-30, err 320001612).
    // About 59.6 bits of the HMAC: still not guessable online.
    public string TokenFor(long userId)
    {
        var hash = HMACSHA256.HashData(_secret, Encoding.ASCII.GetBytes(userId.ToString()));
        var value = BinaryPrimitives.ReadUInt64BigEndian(hash) % 900_000_000_000_000_000UL;
        return (100_000_000_000_000_000UL + value).ToString(CultureInfo.InvariantCulture);
    }

    // Several servers (or test hosts) can start at once in one folder. The file is written to a temp name and renamed
    // into place, so nobody reads it half-written. Only the holder of the .lock file creates it: File.Move without
    // overwrite did not stop two servers on Linux from each keeping their own secret (2026-12-07). The lock file stays
    // (deleting it would reopen the race); the OS releases the lock when a process dies. Reads and the lock are retried
    // while another process holds the file (an IOException). A file shorter than 32 bytes is replaced, as before.
    // (CI flake 2026-11-30: user/auth answered 500 when two test hosts raced on this file.)
    private static byte[] LoadOrCreateSecret(string path)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            try
            {
                var replaceShortFile = false;
                if (File.Exists(path))
                {
                    var existing = File.ReadAllBytes(path);
                    if (existing.Length >= 32)
                        return existing;
                    if (attempt < 20)
                    {
                        Thread.Sleep(25);
                        continue;
                    }
                    replaceShortFile = true;
                }

                using var creating = new FileStream($"{path}.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                if (File.Exists(path) && new FileInfo(path).Length >= 32)
                    continue;   // another server created it while this one waited for the lock

                var secret = RandomNumberGenerator.GetBytes(32);
                var temp = $"{path}.{Guid.NewGuid():N}.tmp";
                File.WriteAllBytes(temp, secret);
                try
                {
                    // Never overwrite a secret another server just created; only a file still too short after 20 tries.
                    File.Move(temp, path, overwrite: replaceShortFile);
                    return secret;
                }
                finally
                {
                    if (File.Exists(temp))
                        File.Delete(temp);
                }
            }
            catch (IOException)
            {
                Thread.Sleep(25);
            }
        }

        throw new IOException($"Could not read or create the account token secret at {path}.");
    }
}

namespace FieldNetworkAssistant.Core.Snmp;

/// <summary>What an SNMP agent says about itself before anybody has signed in.</summary>
/// <param name="Id">The engine identifier, in hexadecimal.</param>
public sealed record SnmpEngine(string Id);

/// <summary>How a device accepted a user.</summary>
/// <param name="Credential">The combination that works, or null.</param>
/// <param name="Matched">The authentication that was accepted although nothing could be read with it.</param>
/// <param name="Requests">How many requests were made.</param>
/// <param name="Unencrypted">The device lets this user read without encryption, and no encryption variant worked.</param>
public sealed record SnmpDetection(
    SnmpFailure Failure,
    SnmpCredential? Credential = null,
    SnmpAuthProtocol? Matched = null,
    int Requests = 0,
    bool Unencrypted = false);

/// <summary>
/// A device does not say which algorithms a user was set up with, but it does say whether a signed request was right.
/// With the user name and passwords typed by the user, the variants are tried one after another against that one
/// device. Passwords are never guessed or altered.
/// </summary>
public static class SnmpDetector
{
    /// <summary>The common ones first.</summary>
    public static readonly IReadOnlyList<SnmpAuthProtocol> Authentication =
        [SnmpAuthProtocol.Sha1, SnmpAuthProtocol.Sha256, SnmpAuthProtocol.Md5, SnmpAuthProtocol.Sha512, SnmpAuthProtocol.Sha384];

    public static readonly IReadOnlyList<SnmpPrivProtocol> Encryption =
        [SnmpPrivProtocol.Aes128, SnmpPrivProtocol.Des, SnmpPrivProtocol.Aes256, SnmpPrivProtocol.Aes256Cisco, SnmpPrivProtocol.Aes192, SnmpPrivProtocol.Aes192Cisco, SnmpPrivProtocol.TripleDes];

    // The error statuses with which a device refuses a signed request for lack of rights.
    private const int NoAccess = 6;
    private const int AuthorizationError = 16;

    /// <param name="privPassword">Empty when the device uses one password for both.</param>
    /// <param name="progress">Called before every request with the variant that is tried.</param>
    public static async Task<SnmpDetection> DetectAsync(
        this SnmpClient client,
        SnmpRequestOptions options,
        string userName,
        string authPassword,
        string privPassword,
        IProgress<(SnmpAuthProtocol Auth, SnmpPrivProtocol Priv)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (privPassword.Length == 0)
        {
            privPassword = authPassword;
        }

        if (await client.DiscoverAsync(options, cancellationToken).ConfigureAwait(false) is { Engine: null } silent)
        {
            return new(silent.Failure == SnmpFailure.None ? SnmpFailure.NoAnswer : silent.Failure, Requests: 1);
        }

        var requests = 1;

        async Task<(SnmpFailure Failure, bool Signed, SnmpCredential Credential)> TryAsync(SnmpAuthProtocol auth, SnmpPrivProtocol priv)
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report((auth, priv));
            requests++;
            var credential = new SnmpCredential
            {
                Version = SnmpVersion.V3,
                UserName = userName,
                Auth = auth,
                AuthPassword = auth == SnmpAuthProtocol.None ? string.Empty : authPassword,
                Priv = priv,
                PrivPassword = priv == SnmpPrivProtocol.None ? string.Empty : privPassword,
            };
            try
            {
                var answer = await client.GetAsync(options, credential, [SnmpSystemReader.UpTime], cancellationToken).ConfigureAwait(false);
                var signed = answer.IsSuccess || (answer.Failure == SnmpFailure.Refused && answer.ErrorStatus is NoAccess or AuthorizationError);
                return (answer.Failure, signed, credential);
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or PlatformNotSupportedException)
            {
                // Windows may refuse an old algorithm; the others are still worth trying.
                return (SnmpFailure.Refused, false, credential);
            }
        }

        if (authPassword.Length == 0)
        {
            var unsigned = await TryAsync(SnmpAuthProtocol.None, SnmpPrivProtocol.None).ConfigureAwait(false);
            return new(unsigned.Failure, unsigned.Failure == SnmpFailure.None ? unsigned.Credential : null, Requests: requests);
        }

        // First the authentication alone: few variants, and most devices answer it even for encrypted users.
        SnmpAuthProtocol? matched = null;
        SnmpCredential? plain = null;
        var undecided = new List<(SnmpAuthProtocol Auth, SnmpFailure Failure)>();
        var rejected = false;
        foreach (var auth in Authentication)
        {
            var result = await TryAsync(auth, SnmpPrivProtocol.None).ConfigureAwait(false);
            if (result.Signed)
            {
                matched = auth;
                plain = result.Failure == SnmpFailure.None ? result.Credential : null;
                break;
            }

            if (result.Failure is SnmpFailure.UnknownUser or SnmpFailure.PortUnreachable or SnmpFailure.NetworkError)
            {
                return new(result.Failure, Requests: requests);
            }

            if (result.Failure == SnmpFailure.WrongAuthentication)
            {
                rejected = true;
            }
            else
            {
                undecided.Add((auth, result.Failure));
            }
        }

        // Then the encryption, with the authentication found, or with those the device said nothing clear about. A
        // device that reports wrong signatures stays silent only about algorithms it does not have.
        var open = undecided.Where(u => !rejected || u.Failure != SnmpFailure.NoAnswer).Select(u => u.Auth);
        foreach (var auth in matched is { } found ? [found] : open.ToArray())
        {
            foreach (var priv in Encryption)
            {
                var result = await TryAsync(auth, priv).ConfigureAwait(false);
                if (result.Failure == SnmpFailure.None)
                {
                    return new(SnmpFailure.None, result.Credential, auth, requests);
                }

                if (result.Failure == SnmpFailure.UnknownUser)
                {
                    return new(result.Failure, Requests: requests);
                }

                // Signed and refused for lack of rights: this is the right pair, the device just shows nothing here.
                if (result.Signed)
                {
                    return new(SnmpFailure.Refused, Matched: auth, Requests: requests);
                }

                if (result.Failure == SnmpFailure.WrongAuthentication)
                {
                    rejected = true;
                    break;
                }

                // The user has no encryption at all.
                if (result.Failure == SnmpFailure.SecurityLevelRefused && matched is not null)
                {
                    return plain is not null
                        ? new(SnmpFailure.None, plain, auth, requests)
                        : new(result.Failure, Matched: auth, Requests: requests);
                }
            }
        }

        if (plain is not null)
        {
            return new(SnmpFailure.None, plain, matched, requests, Unencrypted: true);
        }

        return matched is not null ? new(SnmpFailure.DecryptionFailed, Matched: matched, Requests: requests)
            : new(rejected || undecided.Count == 0 ? SnmpFailure.WrongAuthentication : undecided[^1].Failure, Requests: requests);
    }
}

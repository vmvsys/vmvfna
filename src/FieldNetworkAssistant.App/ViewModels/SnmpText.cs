using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Snmp;

namespace FieldNetworkAssistant.App.ViewModels;

/// <summary>Texts about SNMP shared by the pages that read devices.</summary>
public static class SnmpText
{
    public static string Explain(SnmpFailure failure, bool community, string detail) => failure switch
    {
        SnmpFailure.NoAnswer when community => L.T("No answer. The address may be wrong, SNMP may be off or filtered, or the community is not accepted: devices stay silent in that case."),
        SnmpFailure.NoAnswer => L.T("No answer. The address may be wrong, or SNMP is off or filtered."),
        SnmpFailure.PortUnreachable => L.T("The device reports that nothing listens on this UDP port."),
        SnmpFailure.UnknownUser => L.T("The device does not know this user name."),
        SnmpFailure.WrongAuthentication => L.T("Authentication failed: check the password and the protocol. It was tried once."),
        SnmpFailure.DecryptionFailed => L.T("The device could not decrypt the request: check the privacy password and protocol."),
        SnmpFailure.SecurityLevelRefused => L.T("The device does not allow this level of authentication and encryption for the user."),
        SnmpFailure.NotInTimeWindow => L.T("The device rejected the time stamp of the request."),
        SnmpFailure.Refused => L.F("The device refused the request. {0}", detail),
        SnmpFailure.InvalidResponse => L.T("The answer is not valid SNMP."),
        SnmpFailure.Untrusted => L.T("The answer was not signed or encrypted as required, so it was not used."),
        _ => L.F("The request could not be sent: {0}", detail),
    };

    /// <summary>Why no combination could be found.</summary>
    public static string Explain(SnmpDetection found) => found switch
    {
        { Failure: SnmpFailure.NoAnswer, Requests: 1 } => L.T("No SNMPv3 agent answered. Check that SNMP version 3 is switched on for this device, that UDP port 161 is not filtered, and that the address is the device's own, not a controller's."),
        { Failure: SnmpFailure.NoAnswer } => L.T("The agent answers, but accepted none of the variants and gave no reason. Take the settings from the device's web page or manual."),
        { Failure: SnmpFailure.WrongAuthentication } => L.T("No authentication variant was accepted: check the password. If it is right, the device uses an algorithm this program does not have; see its manual."),
        { Failure: SnmpFailure.DecryptionFailed, Matched: { } auth } => L.F("Authentication {0} matches, but no encryption variant worked: check the privacy password.", Auth(auth)),
        { Matched: { } auth } => L.F("Authentication {0} matches, but the device does not let this user read the system information.", Auth(auth)),
        _ => Explain(found.Failure, false, string.Empty),
    };

    public static string Auth(SnmpAuthProtocol protocol) => AuthChoices().First(c => c.Value == protocol).Name;

    public static string Priv(SnmpPrivProtocol protocol) => PrivChoices().First(c => c.Value == protocol).Name;

    public static string Version(SnmpVersion version) => version switch
    {
        SnmpVersion.V1 => "v1",
        SnmpVersion.V3 => "v3",
        _ => "v2c",
    };

    public static IReadOnlyList<Choice<SnmpAuthProtocol>> AuthChoices() =>
    [
        new(SnmpAuthProtocol.None, L.T("None")),
        new(SnmpAuthProtocol.Md5, "MD5"),
        new(SnmpAuthProtocol.Sha1, "SHA-1"),
        new(SnmpAuthProtocol.Sha256, "SHA-256"),
        new(SnmpAuthProtocol.Sha384, "SHA-384"),
        new(SnmpAuthProtocol.Sha512, "SHA-512"),
    ];

    public static IReadOnlyList<Choice<SnmpPrivProtocol>> PrivChoices() =>
    [
        new(SnmpPrivProtocol.None, L.T("None")),
        new(SnmpPrivProtocol.Des, "DES"),
        new(SnmpPrivProtocol.TripleDes, "3DES"),
        new(SnmpPrivProtocol.Aes128, "AES-128"),
        new(SnmpPrivProtocol.Aes192, "AES-192"),
        new(SnmpPrivProtocol.Aes256, "AES-256"),
        new(SnmpPrivProtocol.Aes192Cisco, "AES-192 (Cisco)"),
        new(SnmpPrivProtocol.Aes256Cisco, "AES-256 (Cisco)"),
    ];
}

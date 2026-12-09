# SNMP

[Russian](../ru/snmp.md)

The program only reads. It sends GET, GETNEXT and GETBULK requests, never SET, and only when you start an operation.
It has no default community strings or passwords and never guesses one.

## Support

| | SNMPv1 | SNMPv2c | SNMPv3 |
|---|---|---|---|
| GET, GETNEXT, walk | yes | yes | yes |
| GETBULK | does not exist in the protocol | yes | yes |
| 64-bit counters | does not exist in the protocol | yes | yes |
| Context name | - | `community@name` for per-VLAN tables | yes |

SNMPv3 security levels: noAuthNoPriv, authNoPriv, authPriv.

| Authentication | Notes |
|---|---|
| MD5, SHA-1 | RFC 3414; weak, kept for installed equipment |
| SHA-256, SHA-384, SHA-512 | RFC 7860 |

| Encryption | Notes |
|---|---|
| DES | RFC 3414; weak |
| 3DES | draft-reeder-snmpv3-usm-3desede; offered by some switches |
| AES-128 | RFC 3826 |
| AES-192, AES-256 | not standardised; key extension of draft-blumenthal |
| AES-192 (Cisco), AES-256 (Cisco) | not standardised; key extension of draft-reeder |

The combinations are compared by the tests with a second, independent implementation (SharpSnmpLib, used by the tests
only) and, where available, with Net-SNMP. Two pairs are **not confirmed** this way: **MD5 with AES-256** and **MD5
with 3DES** - for both, the other library's key differs after 24 bytes from the draft's formula, which this program
follows. If a switch refuses one of them, use SHA authentication.

## Finding an agent and the algorithms

**Which devices have SNMP.** A scan with ports and **Identify** send the first message of SNMPv3 to UDP 161: an agent
answers with its engine identifier. Nothing secret is sent and nothing is read. Agents limited to versions 1 and 2c may
stay silent; those can only be checked on the SNMP page with their community.

**Which algorithms a user has.** A device does not tell. It only says whether a signed request was right. **Detect
algorithms** on the SNMP page therefore tries the variants with the name and passwords you typed, on that one device:
first the authentication (SHA-1, SHA-256, MD5, SHA-512, SHA-384), then the encryption (AES-128, DES, AES-256, AES-192
and their Cisco forms, 3DES), then reads the device. It does not guess or alter passwords. Usually a few requests are
enough; at most about forty. A device that counts failed logins sees the wrong variants as such.

You still need the **user name and the password(s)**. Leave the privacy password empty if the device has only one.

**UniFi** offers a user name and one password; according to Ubiquiti's help article
[SNMP Monitoring in UniFi Network](https://help.ui.com/hc/en-us/articles/33502980942615-SNMP-Monitoring-in-UniFi-Network)
it uses SHA authentication and AES-128, with that password for both. **Not verified on hardware by this project.**

## Credential profiles

A profile (Infrastructure page, "SNMP profiles") holds the version, user name, algorithms, context, port, timeout and
retries. Community strings and passwords are kept by Windows Credential Manager for your account, or only in memory
until the program closes if you choose not to store them. They are never written to program files, logs, reports or
exported sites. Profiles belong to a site; a copied or imported site gets the settings but no secrets.

## MIBs

Object names, value texts and ready-made sets of subtrees are data: [data/snmp-mibs.json](../../data/snmp-mibs.json).
A file `snmp-mibs.json` of the same shape in the program's data folder adds to it or replaces entries.

| MIB | Used for |
|---|---|
| SNMPv2-MIB | system group |
| IF-MIB | interfaces, speeds, counters, descriptions, interface stack |
| IEEE8023-LAG-MIB | members of aggregated links |
| BRIDGE-MIB | bridge ports, forwarding table |
| Q-BRIDGE-MIB | VLANs, filtering databases, forwarding table per VLAN, port VLAN |
| CISCO-VTP-MIB | VLAN list for per-VLAN reading |
| LLDP-MIB, LLDP-EXT-DOT1-MIB | neighbours |
| CISCO-CDP-MIB | CDP neighbours |
| ENTITY-MIB | chassis, modules, serial numbers |
| POWER-ETHERNET-MIB | PoE ports and power budget |
| CISCO-POWER-ETHERNET-EXT-MIB | allocated and measured power per port |

A table a device does not return is shown as empty. The protocol cannot tell whether it is unsupported, hidden from the
credential by a view, or really empty.

## Preparing a switch

- Enable SNMP, preferably version 3, with a read-only account.
- The view of that account must include `1.3.6.1` (standard tables), `1.0.8802` (LLDP) and `1.2.840` (link aggregation).
- Allow requests from the address of the computer if the switch restricts managers.
- Cisco IOS shows one VLAN per community or context: switch on "Read each VLAN (Cisco)" for the switch.

### Dahua switches

From Dahua manuals; **not verified on hardware by this project**.

- Web interface: *Advanced > Configuration > Security > SNMP* with the pages System, Trap, Communities, Users, Groups
  and Views (16/24-port PoE managed switch,
  [Web Config Manual V1.0.0, 9 August 2018](https://www.dahuasecurity.com/asset/upload/uploads/soft/20191129/User-Manual_DH-PFS4218-16GT-190.pdf)).
  Communities can be limited to source addresses; SNMPv3 users have the three security levels; views choose which OID
  subtrees are visible.
- Earlier manual (V1.0.5, [copy on a distributor's site](https://www.fsm.fi/downloads/products/p/pfs4218-16et-240-v3/Dahua_16-24-Port_PoE_Switch_Web_Config_Manual_V1_0_5.pdf)):
  *Device > SNMP Settings*; SNMPv3 authentication MD5 or SHA; the settings table states "3DES only" while its example
  mentions DES. Choose in the profile what the switch shows. That manual gives `public` and `private` as default
  communities: change them on the switch.
- Product pages state SNMP v1/v2c/v3 (for example
  [PFS4226-24GT-370](https://www.dahuasecurity.com/in/products/Transmission/PoE-Switches/All-gigabit-PoE-Switch/PFS4226-24GT-370)).
- The manuals read for this project **contain no list of supported MIBs and no MIB download**. What they say:
  - "All managed devices have their own MIB file", to be compiled on the management system (V1.0.5, above).
  - Information received by LLDP is kept "in the form of standard MIB" so that a management system can query it
    (V1.0.0, above, and the
    [Ethernet Switch (Managed Switch) manual V1.0.0](https://www.fsm.fi/downloads/products/h/hs4412-8et-120/Dahua_Ethernet_Switch_(Managed_Switch)_User_Manual_V1_0_0.pdf)).
  - An 8-port L2 managed PoE switch manual
    ([V1.0.1, copy](https://ami-com.ru/upload/iblock/d13/enpw6c4s1noxbnz8tyempvbpwxixz47r.pdf)) offers MD5 or SHA
    authentication and AES or DES encryption, and shows a view that includes `.1.3.6.1`.
- So the MAC table, VLAN, PoE and entity tables are not promised by these documents. Which of the tables above a model
  answers has to be checked on the device; see the [hardware checklist](../HARDWARE_TEST_CHECKLIST.md). The MIB
  file of a model can be requested from Dahua support or the supplier.
- The community MIB `DAHUA-SNMP-MIB` (enterprise 1004849) describes cameras and recorders; it is not used for
  switches.

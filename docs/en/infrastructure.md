# Switches, port mapping, LLDP/CDP, topology, PoE

[Russian](../ru/infrastructure.md)

Everything on this page is built from tables read over SNMP (see [SNMP](snmp.md)). Nothing on a switch is changed.
**None of these functions has been verified on a physical switch by this project**; they are tested against a
simulated SNMP agent. See the [hardware checklist](../HARDWARE_TEST_CHECKLIST.md).

## Reading a switch

1. *Infrastructure -> SNMP profiles*: create a profile with the version and access details.
2. *Infrastructure -> Switches*: enter the address, choose the profile, **Add switch**, then **Read** (or **Read all**).
3. The tabs show the interfaces, the MAC address table, VLANs, neighbours, hardware and which tables the device
   answered. A failed reading keeps the earlier tables and says why.

On Cisco IOS switches turn on **Read each VLAN (Cisco)**: the forwarding table is then read per VLAN with
`community@vlan` or the context `vlan-N`.

## Switch port of a device

*Find port* (or **Find switch port** on a device) follows the chain: MAC address -> forwarding table -> bridge port ->
interface -> port. Every step comes from a table that was read.

| Confidence | Meaning |
|---|---|
| confirmed by the device | the device on the port identified itself with LLDP or CDP |
| high | the only address learned on the port, no switch behind it |
| medium | a few addresses share the port (for example a telephone with a computer behind it), a link aggregation, or an incompletely read table |
| low: leads further | the port leads to another switch or access point, or carries many addresses |

A port that leads further is never given as the answer. The result lists its evidence, the age of the tables, and, when
nothing is found, the possible reasons (aging, a switch not read, per-VLAN tables, permissions). The program never
fills a gap by guessing. Ports found are recorded with the devices in the device list, with the time of the tables.

## LLDP and CDP

Two sources, shown separately:

- **Over SNMP** (LLDP-MIB, CISCO-CDP-MIB): neighbours of every port of a read switch. Where the switch does not say
  which interface an LLDP port number belongs to, the port is marked as inferred.
- **On the cable** (*Infrastructure -> Cable neighbours*): listens on the chosen interface for the announcements the
  switch sends by itself, usually within 30 to 60 seconds, and shows the switch, port, VLAN, voice VLAN and management
  address. It uses packet capture (see [packet capture](packet-capture.md)) limited to these two kinds of frames; the
  temporary file is deleted.

## Topology

A drawing built from the read switches, the device list and this computer. Each line states how it is known:

| Class | Source |
|---|---|
| Confirmed physical | both switches report each other, or Windows reports the Wi-Fi association of this computer |
| LLDP/CDP | one side reports the neighbour |
| Forwarding table (SNMP) | the only device on a switch port |
| Inferred | tables that allow other explanations; the way to the default gateway through the access point or switch port of this computer |
| Physical path unknown | a logical relation, for example the default gateway when nothing is known in between |

The default gateway is on the same local network as this computer, so whatever the computer is attached to lies between
them: gateway - access point - computer. It is drawn at the top. If the access point is the gateway itself and Windows
reports the same address for both, they are one node.

Drag to move, wheel or `+`/`-` to zoom, click for details and sources, search by name, IP or MAC, filter by class,
hide end devices. Export to SVG, JSON or CSV writes what is shown. Devices without any known link are listed only on
request.

## Power over Ethernet

*Infrastructure -> PoE* explains POWER-ETHERNET-MIB: per port the state, class, counters of refusals, overloads and
short circuits since the switch started, and per power group the budget, consumption and threshold.

- Power per port (allocated, measured) exists only where the switch has the Cisco extension MIB. Otherwise it is shown
  as *Not available*; the class limit of IEEE 802.3 is shown separately and is not a measurement.
- The standard MIB does not say which interface a PoE port is. The program infers it from the interface name or the
  bridge port number and says so.
- Vendor MIBs whose units could not be confirmed from official documents are not used.
- Ports cannot be switched on, off or restarted from the program.

## Reports and comparison

Reports can include the switches, the ports of devices, PoE and the topology. Saved scans record the switch port, VLAN,
PoE state and links known at that moment; read the switches before scanning to compare them later.

## Dahua and other switches

See [preparing a switch](snmp.md#preparing-a-switch).

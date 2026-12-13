---
id: law-firewall-network
title: Firewall and network
client: law-office
tags: [network, firewall, vpn, wifi]
updated: 2026-10-02
---

# Firewall and network

## Overview

Harper & Lane Law uses a Fortinet FortiGate 60F firewall at the main office, managed by the MSP. The internet
connection is 500 Mbps fiber with a 4G backup link for failover. There are three networks: Staff (VLAN 10),
Printers and phones (VLAN 20) and Guest Wi-Fi (VLAN 30, internet only).

## Admin access

- Only the MSP network team has admin access to the FortiGate. Credentials are in the password vault entry "HL-FW01".
- The managing partner, Dana Harper, must approve any firewall rule change by email before it is made.
- Admin sign-in is only allowed from the MSP office IP range and requires MFA.
- Every change is logged in the client's change log with the approval email attached.

## Remote attorney VPN

Remote attorneys connect with FortiClient VPN using their Microsoft 365 account (SAML sign-in with MFA).
If a user can't connect, check that they are in the "HL-VPN-Users" group in Entra ID and that FortiClient is on
the version listed in the vault notes. Split tunneling is off: all traffic goes through the office.

## Guest Wi-Fi

The guest network password changes on the first Monday of each month. The office manager prints the new
password for the conference rooms. Guests can't reach staff devices or printers.

## Internet outage

If the fiber link drops, the firewall fails over to the 4G backup within about 60 seconds. Video calls may drop
once during the switch. Check the FortiGate SD-WAN status to see which link is active, then call the fiber provider.

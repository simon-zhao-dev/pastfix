---
id: construction-site-connectivity
title: Job site internet and VPN
client: construction-company
tags: [network, lte, vpn, job site, trailer]
updated: 2026-10-05
---

# Job site internet and VPN

## Overview

Northgate Builders' head office uses a Meraki MX firewall. Each active job site has a site trailer with a
cellular (LTE/5G) router, a Meraki MX67C, which connects back to the office over Meraki Auto VPN. Field staff
reach plans and the project management system through that tunnel.

## Setting up a new site trailer

1. Assign a spare MX67C from the office stock list and insert a carrier SIM from the vault entry "NB-SIMs".
2. Claim it in the Meraki dashboard under the "Job sites" network template and name it after the job number.
3. Mount the external antenna as high as possible on the trailer.
4. Confirm the Auto VPN tunnel shows green before handing over.

## Slow or no internet on site

Check signal strength in the Meraki dashboard. Below -105 dBm, move or raise the antenna before calling the
carrier. Check the monthly data cap: video calls and plan downloads use most of it. If the cap is hit, the
carrier slows the SIM until the next cycle; the project manager can approve a top-up.

## Closing a site

Unclaim the router, cancel or reassign the SIM, and return the hardware to the office stock list.

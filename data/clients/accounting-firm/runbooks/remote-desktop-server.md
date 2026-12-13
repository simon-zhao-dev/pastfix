---
id: accounting-rds
title: Tax software remote desktop server
client: accounting-firm
tags: [rds, remote desktop, tax software, licensing]
updated: 2026-09-30
---

# Tax software remote desktop server

## Overview

Ledgerline Accounting runs its tax preparation and write-up software on one Windows remote desktop server,
LLA-RDS01, hosted in the MSP's data center. Staff connect from the office or home through the Remote Desktop
Gateway at rds.ledgerline-demo.example. Client data never lives on staff laptops.

## Connecting

- Staff use the "Ledgerline Apps" RemoteApp feed, set up by Intune on every laptop.
- Sign-in is the user's Microsoft 365 account with MFA through the gateway.
- If the feed is missing, re-run the Intune "RDS Feed" script from Company Portal.

## Slow sessions

Check the number of signed-in users and memory use in Server Manager first. During tax season (February to
April 15) the server is resized to 64 GB RAM on February 1 and back to 32 GB on April 30. If one session is
stuck, sign that user out from Server Manager instead of rebooting the whole server.

## Tax software updates and licensing

The tax software vendor ships updates weekly in season. Install them after 7 PM, after confirming nobody is
signed in. The license key is per firm and stored in the vault entry "LLA-TaxLicense". The firm's EFIN and
e-file credentials are managed by the owner, Priya Raman, never by the MSP.

---
id: dental-new-workstation
title: New workstation setup
client: dental-clinic
tags: [onboarding, workstation, pc, imaging]
updated: 2026-07-30
---

# New workstation setup

## Overview

New PCs are Dell OptiPlex small form factor, enrolled in Intune through Windows Autopilot. Operatory PCs need the
imaging software and the intraoral sensor driver; front desk PCs need the receipt printer and card reader.

## Steps for every PC

1. Register the device hash in Intune (Autopilot) before it ships to the practice.
2. Unbox on site, connect to the wired network (staff VLAN), sign in with the user's Microsoft 365 account.
3. Wait for the "BSD-Standard" Intune policy to finish installing apps (about 45 minutes).
4. Map the S: drive to \\BSD-SRV01\Shared through the Intune drive mapping script.
5. Confirm BitLocker is on and the recovery key is saved in Intune.

## Operatory PCs

- Install the imaging software client from \\BSD-SRV01\Installs\Imaging, version must match the server.
- Install the intraoral sensor driver, then test a capture with the dentist present.
- Set the PC to never sleep while plugged in, so captures aren't interrupted.

## Front desk PCs

- Add the receipt printer (Epson TM series) on USB and print a test receipt.
- Pair the card reader through the payment provider's setup app. The practice manager holds the merchant login.
- Add the frontdesk@ shared mailbox in Outlook (see the Outlook sync runbook).

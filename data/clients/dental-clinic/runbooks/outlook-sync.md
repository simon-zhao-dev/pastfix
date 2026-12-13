---
id: dental-outlook-sync
title: Outlook sync and mailbox issues
client: dental-clinic
tags: [email, outlook, microsoft-365, sync]
updated: 2026-09-12
---

# Outlook sync and mailbox issues

## Overview

All staff use Outlook (Microsoft 365 Apps) with Exchange Online mailboxes. The front desk PCs share the
frontdesk@ shared mailbox, added as a second mailbox in each front desk user's Outlook profile.
Cached Exchange Mode is on for everyone, with 12 months of mail kept offline.

## Quick checks

1. Check the Microsoft 365 service health page for Exchange Online incidents.
2. Ask whether Outlook on the web shows the missing or stuck email. If it does, the problem is the local Outlook profile, not the mailbox.
3. Look at the Outlook status bar: "Disconnected" or "Working offline" means a network or sign-in problem.
4. Check free disk space on the PC. Outlook stops syncing when the drive has less than 5 GB free.

## Emails stuck in the Outbox

- Open the Outbox, move the stuck message to Drafts, then send it again.
- Attachments over 25 MB are rejected by the practice's mail policy. Ask the user to share large X-ray exports through OneDrive instead.
- If several messages are stuck, restart Outlook in safe mode (outlook.exe /safe) and send again.

## Rebuild the Outlook profile

Use this when Outlook on the web is correct but the desktop app is not syncing.

1. Close Outlook. Open Control Panel, Mail (Microsoft Outlook), Show Profiles.
2. Add a new profile named "BSD-2026" and sign in with the user's Microsoft 365 account.
3. Set "Always use this profile" to the new profile.
4. Open Outlook and wait for the first sync to finish (about 20 minutes for front desk mailboxes).
5. Re-add the frontdesk@ shared mailbox if it doesn't appear on its own after one hour.
6. Remove the old profile after the user confirms mail and calendar look right.

## Shared mailbox not updating

The frontdesk@ shared mailbox is cached separately. If it stops updating while the user's own mailbox works,
turn off "Download shared folders" in the Cached Exchange Mode settings, restart Outlook, then turn it back on.

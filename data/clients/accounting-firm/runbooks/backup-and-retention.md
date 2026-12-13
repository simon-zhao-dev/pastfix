---
id: accounting-backup-retention
title: Backup and record retention
client: accounting-firm
tags: [backup, retention, restore, records]
updated: 2026-08-22
---

# Backup and record retention

## Overview

LLA-RDS01 and the file share are backed up by the MSP's Veeam server every 4 hours during business hours and
nightly, with copies to immutable cloud storage. Microsoft 365 mail and OneDrive are backed up separately by
the MSP's cloud backup service.

## Retention

Client tax records are kept for 7 years. Backups are kept 30 days on site and 7 years in cloud storage for the
monthly copies. Never delete a client folder; move it to the "Closed clients" share instead.

## Restore a file or folder

Use Veeam's file-level restore from the latest restore point before the problem. Restore to the original
location with a "_restored" suffix, so the user can compare before replacing anything.

## Restore an email

Use the cloud backup console, search the user's mailbox by subject and date, and restore to a "Restored"
folder in the same mailbox.

---
id: dental-backup-setup
title: Backup setup and restore
client: dental-clinic
tags: [backup, nas, restore, imaging]
updated: 2026-10-14
---

# Backup setup and restore

## Overview

Bright Smile Dental keeps patient records and dental imaging on the local server BSD-SRV01. Backups follow a
3-2-1 setup: the server backs up nightly to a Synology NAS in the comms cupboard, and the NAS copies each
backup to encrypted cloud storage. The practice management database also exports a nightly dump.

## Backup schedule

| What | Where | When | Kept for |
| --- | --- | --- | --- |
| Full server image | Synology NAS (BSD-NAS01) | Nightly 11:30 PM | 30 days |
| Imaging folder (X-rays) | Synology NAS | Every 4 hours, 7 AM to 7 PM | 14 days |
| NAS copy to cloud | Encrypted cloud bucket | Nightly 2:00 AM | 1 year |
| Practice database dump | BSD-SRV01 D:\DBExports, then NAS | Nightly 10:00 PM | 30 days |

## Check that backups ran

Backup reports are emailed to the MSP alerts mailbox every morning at 6 AM. A missing report counts as a failure.
In the Synology dashboard, Hyper Backup should show "Success" for every task in the last 24 hours.

## Restore a single file

1. Sign in to the NAS web portal (DSM) with the MSP admin account from the password vault.
2. Open Hyper Backup Explorer and choose the backup task "BSD-SRV01-Files".
3. Pick the date before the file was lost, browse to the folder and select the file.
4. Restore to the original location with "Keep both" so nothing is overwritten.
5. Ask the staff member to confirm the file opens.

## Restore the imaging folder

Imaging restores need the imaging software closed on every PC first, or the database index breaks.
Call the front desk to close it, restore the X-ray folder from the 4-hourly task, then restart the imaging service on BSD-SRV01.

## Who to contact

The practice manager approves any restore that replaces patient data. The imaging software vendor support line
is in the password vault notes for BSD-SRV01.

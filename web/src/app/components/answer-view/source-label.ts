import type { SourceRef } from '../../api/api-client';

/** The short text on a citation chip: the ticket ID, or the runbook section heading. */
export function sourceLabel(source: SourceRef): string {
  return source.kind === 'ticket' ? (source.ticketId ?? source.id) : (source.section ?? source.title);
}

/** What a screen reader says for a chip, e.g. "Source: Outlook sync and mailbox issues, Quick checks" or "Source: DC-1042, Mailbox stuck syncing". */
export function sourceAriaLabel(source: SourceRef): string {
  if (source.kind === 'ticket') {
    return `Source: ${source.ticketId ?? source.id}, ${source.title}`;
  }
  return source.section ? `Source: ${source.title}, ${source.section}` : `Source: ${source.title}`;
}

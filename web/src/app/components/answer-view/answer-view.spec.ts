import { TestBed } from '@angular/core/testing';
import type { SourceRef } from '../../api/api-client';
import type { Turn } from '../../state/chat.store';
import { AnswerView } from './answer-view';

const runbook: SourceRef = {
  id: 'outlook-sync#quick-checks',
  kind: 'runbook',
  title: 'Outlook sync and mailbox issues',
  section: 'Quick checks',
  runbookId: 'outlook-sync',
};
const ticket: SourceRef = { id: 'DC-1042', kind: 'ticket', title: 'Mailbox stuck syncing', ticketId: 'DC-1042' };

function turn(change: Partial<Turn> = {}): Turn {
  return {
    id: 1,
    question: 'How?',
    mode: 'keyword',
    sources: [runbook, ticket],
    text: 'Reset the profile [outlook-sync#quick-checks] as in [DC-1042].',
    citations: new Set([runbook.id, ticket.id]),
    status: 'done',
    usage: null,
    dropped: 0,
    truncated: false,
    errorMessage: null,
    ...change,
  };
}

function setup(t: Turn) {
  const fixture = TestBed.createComponent(AnswerView);
  fixture.componentRef.setInput('turn', t);
  fixture.componentRef.setInput('clientName', 'Acme Dental');
  const cited: SourceRef[] = [];
  fixture.componentInstance.cite.subscribe((s) => cited.push(s));
  fixture.detectChanges();
  return { el: fixture.nativeElement as HTMLElement, cited };
}

describe('AnswerView', () => {
  it('draws citations as buttons with labels for screen readers', () => {
    const { el } = setup(turn());
    const chips = [...el.querySelectorAll<HTMLButtonElement>('button.cite')];
    expect(chips.map((c) => c.tagName)).toEqual(['BUTTON', 'BUTTON']);
    expect(chips.map((c) => c.getAttribute('aria-label'))).toEqual([
      'Source: Outlook sync and mailbox issues, Quick checks',
      'Source: DC-1042, Mailbox stuck syncing',
    ]);
    expect(chips.map((c) => c.textContent!.trim())).toEqual(['Quick checks', 'DC-1042']);
  });

  it('emits the source when a chip is clicked', () => {
    const { el, cited } = setup(turn());
    el.querySelectorAll<HTMLButtonElement>('button.cite')[1].click();
    expect(cited).toEqual([ticket]);
  });

  it('opens a source from the source list too, and marks cited ones', () => {
    const { el, cited } = setup(turn({ citations: new Set([ticket.id]) }));
    const items = [...el.querySelectorAll<HTMLButtonElement>('app-source-list button')];
    expect(items.length).toBe(2);
    items[0].click();
    expect(cited).toEqual([runbook]);
    expect(el.querySelectorAll('app-source-list .cited').length).toBe(1);
  });

  it('draws no chip for a bracket that was never cited', () => {
    const { el } = setup(turn({ citations: new Set() }));
    expect(el.querySelectorAll('button.cite').length).toBe(0);
  });
});

import { TestBed } from '@angular/core/testing';
import { Composer } from './composer';

function setup(inputs: { unavailableReason?: string | null; streaming?: boolean; checkPending?: boolean } = {}) {
  const fixture = TestBed.createComponent(Composer);
  fixture.componentRef.setInput('unavailableReason', inputs.unavailableReason ?? null);
  fixture.componentRef.setInput('streaming', inputs.streaming ?? false);
  fixture.componentRef.setInput('checkPending', inputs.checkPending ?? false);
  const sent: string[] = [];
  fixture.componentInstance.send.subscribe((text) => sent.push(text));
  fixture.detectChanges();
  const el: HTMLElement = fixture.nativeElement;
  const textarea = el.querySelector('textarea')!;
  const type = (value: string) => {
    textarea.value = value;
    textarea.dispatchEvent(new Event('input'));
    fixture.detectChanges();
  };
  const key = (init: KeyboardEventInit) => {
    const event = new KeyboardEvent('keydown', { ...init, cancelable: true });
    textarea.dispatchEvent(event);
    fixture.detectChanges();
  };
  return { fixture, el, textarea, sent, type, key };
}

describe('Composer', () => {
  it('Enter sends the trimmed text and clears the box', () => {
    const { textarea, sent, type, key } = setup();
    type(' How? ');
    key({ key: 'Enter' });
    expect(sent).toEqual(['How?']);
    expect(textarea.value).toBe('');
  });

  it('Shift+Enter does not send', () => {
    const { sent, type, key } = setup();
    type('How?');
    key({ key: 'Enter', shiftKey: true });
    expect(sent).toEqual([]);
  });

  it('is disabled, with the reason, when answers are unavailable', () => {
    const { el, textarea, sent, type, key } = setup({ unavailableReason: 'No key.' });
    type('How?');
    key({ key: 'Enter' });
    expect(textarea.disabled).toBe(true);
    expect(el.querySelector<HTMLButtonElement>('button[type=submit]')!.disabled).toBe(true);
    expect(el.textContent).toContain('No key.');
    expect(sent).toEqual([]);
  });

  it('shows Stop instead of Send while streaming', () => {
    const { el } = setup({ streaming: true });
    const buttons = [...el.querySelectorAll('button')].map((b) => b.textContent!.trim());
    expect(buttons).toEqual(['Stop']);
  });

  it('does not send while the bot check has no token', () => {
    const { el, sent, type, key } = setup({ checkPending: true });
    type('How?');
    key({ key: 'Enter' });
    expect(sent).toEqual([]);
    expect(el.textContent).toContain('Waiting for the bot check');
  });
});

import { signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ApiStatusStore } from '../../state/api-status.store';
import { ChallengeStore } from '../../state/challenge.store';
import { loadRuntimeConfig } from '../../config/app-config';
import { TurnstileApi, type TurnstileGlobal } from './turnstile-api';
import { Turnstile } from './turnstile.component';

type Options = Parameters<TurnstileGlobal['render']>[1];

async function setup(options: { challenge: boolean; siteKey: string | null; loadFails?: boolean }) {
  await loadRuntimeConfig(() =>
    Promise.resolve(new Response(JSON.stringify({ turnstileSiteKey: options.siteKey }))),
  );
  let rendered: Options | null = null;
  const fake: TurnstileGlobal = {
    render: vi.fn((_host: HTMLElement, o: Options) => {
      rendered = o;
      return 'widget-1';
    }),
    reset: vi.fn(),
    remove: vi.fn(),
  };
  const load = vi.fn(() =>
    options.loadFails ? Promise.reject(new Error('blocked')) : Promise.resolve(fake),
  );
  TestBed.configureTestingModule({
    providers: [
      { provide: TurnstileApi, useValue: { load } },
      { provide: ApiStatusStore, useValue: { health: signal({ challenge: options.challenge }) } },
    ],
  });
  const fixture = TestBed.createComponent(Turnstile);
  fixture.detectChanges();
  return {
    fixture,
    fake,
    load,
    challenge: TestBed.inject(ChallengeStore),
    options: () => rendered!,
  };
}

const settle = () => new Promise((r) => setTimeout(r));

describe('Turnstile widget', () => {
  afterEach(() => loadRuntimeConfig(() => Promise.resolve(new Response('{}'))));

  it('renders nothing and loads no script when the server asks for no check', async () => {
    const { fixture, load, fake } = await setup({ challenge: false, siteKey: 'site' });
    await settle();
    expect(fixture.nativeElement.querySelector('.widget')).toBeNull();
    expect(load).not.toHaveBeenCalled();
    expect(fake.render).not.toHaveBeenCalled();
  });

  it('loads no script when there is no site key', async () => {
    const { load } = await setup({ challenge: true, siteKey: null });
    await settle();
    expect(load).not.toHaveBeenCalled();
  });

  it('renders a widget with the site key and passes the token on, clearing it on expiry or error', async () => {
    const { fixture, fake, challenge, options } = await setup({
      challenge: true,
      siteKey: 'site-key',
    });
    await settle();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('.widget')).not.toBeNull();
    expect(fake.render).toHaveBeenCalledTimes(1);
    expect(options().sitekey).toBe('site-key');
    expect(challenge.pending()).toBe(true);

    options().callback('tok');
    expect(challenge.token()).toBe('tok');
    expect(challenge.pending()).toBe(false);
    options()['expired-callback']();
    expect(challenge.token()).toBeNull();
    options().callback('tok2');
    options()['error-callback']();
    expect(challenge.token()).toBeNull();
  });

  it('resets the widget when the store is reset', async () => {
    const { fixture, fake, challenge, options } = await setup({
      challenge: true,
      siteKey: 'site-key',
    });
    await settle();
    fixture.detectChanges();
    options().callback('tok');
    challenge.reset();
    fixture.detectChanges();
    expect(challenge.token()).toBeNull();
    expect(fake.reset).toHaveBeenCalledWith('widget-1');
  });

  it('says so when the script cannot be loaded', async () => {
    const { fixture } = await setup({ challenge: true, siteKey: 'site-key', loadFails: true });
    await settle();
    fixture.detectChanges();
    expect(fixture.nativeElement.querySelector('[role="alert"]').textContent).toContain(
      'could not be loaded',
    );
  });
});

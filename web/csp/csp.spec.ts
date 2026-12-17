import { expect, test, type Page } from '@playwright/test';

/**
 * The production CSP from infra/scripts/write-web-config.sh, in a real browser: the built app, served with the
 * generated staticwebapp.config.json headers (csp/serve-dist.mjs), must start without a single CSP violation, and
 * Angular's component styles (injected as <style> elements at runtime) must apply. Offline: the API host is never
 * reached (its requests are aborted), and there's no Turnstile or Entra call on these pages.
 */
const apiOrigin = 'https://api.csp.invalid';

async function open(page: Page, path: string): Promise<string[]> {
  const violations: string[] = [];
  page.on('console', (message) => {
    if (message.text().includes('Content Security Policy')) {
      violations.push(message.text());
    }
  });
  await page.addInitScript(() => {
    document.addEventListener('securitypolicyviolation', (e) => {
      console.error(`Content Security Policy violation: ${e.violatedDirective} ${e.blockedURI}`);
    });
  });
  await page.route(`${apiOrigin}/**`, (route) => route.abort());
  const response = await page.goto(path);
  expect(response?.status()).toBe(200);
  expect(response?.headers()['content-security-policy']).toContain("style-src 'self' 'unsafe-inline'");
  await expect(page.locator('main#main')).toBeAttached();
  return violations;
}

test('the app starts under the production CSP and its component styles apply', async ({ page }) => {
  const violations = await open(page, '/');

  // From app.css (a component style): without it, main has no max-width and the skip link sits in the flow.
  await expect(page.locator('main#main')).toHaveCSS('max-width', '768px');
  await expect(page.locator('a.skip-link')).toHaveCSS('position', 'absolute');
  expect(violations).toEqual([]);
});

test('an /admin deep link is served the app (navigation fallback) under the CSP', async ({ page }) => {
  const violations = await open(page, '/admin');

  await expect(page.locator('main#main')).toHaveCSS('max-width', '768px');
  expect(violations).toEqual([]);
});

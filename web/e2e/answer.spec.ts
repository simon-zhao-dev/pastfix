import AxeBuilder from '@axe-core/playwright';
import { expect, test } from '@playwright/test';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';

// The golden question whose expected ticket is DC-1042; the host's scripted model answers it citing DC-1042.
const CITED_QUESTION =
  'How did we fix Outlook sync last time? New emails not showing in Outlook but fine on the web.';
// Any other question: the scripted model streams a little text, then waits until it is stopped.
const STOPPED_QUESTION = 'Who replaced the toner in the front desk printer?';
const STOPPED_TEXT = 'Checking the past tickets for this';

/** One ticket's fields from the repo's demo data, so the test checks the panel against the source itself. */
function ticket(id: string): Record<string, string> {
  const lines = readFileSync(
    join(__dirname, '../../data/clients/dental-clinic/tickets.csv'),
    'utf8',
  ).split(/\r?\n/);
  const header = csvFields(lines[0]);
  const row = lines.find((line) => line.startsWith(`${id},`));
  if (!row) {
    throw new Error(`${id} is not in tickets.csv`);
  }
  const fields = csvFields(row);
  return Object.fromEntries(header.map((name, i) => [name, fields[i]]));
}

/** Splits one CSV line (quoted fields, "" for a quote inside one). */
function csvFields(line: string): string[] {
  return [...line.matchAll(/(?:^|,)(?:"((?:[^"]|"")*)"|([^,]*))/g)].map(
    (m) => m[1]?.replaceAll('""', '"') ?? m[2],
  );
}

test('asks, streams, opens a cited ticket, stops a second answer, and has no serious accessibility violations', async ({
  page,
}) => {
  const dc1042 = ticket('DC-1042');

  // Pick the client with the keyboard.
  await page.goto('/');
  const client = page.getByRole('link', { name: /Bright Smile Dental/ });
  await client.focus();
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL(/\/clients\/dental-clinic$/);
  await expect(page.getByRole('heading', { level: 1, name: 'Bright Smile Dental' })).toBeVisible();

  // Ask; Enter sends.
  const box = page.getByRole('textbox', { name: 'Your question' });
  await expect(box).toBeEnabled(); // answers are on in the host
  await box.focus();
  await page.keyboard.type(CITED_QUESTION);
  await page.keyboard.press('Enter');

  const first = page.locator('app-answer-view').nth(0);
  await expect(first.locator('p.text')).toContainText(
    'Rebuild the Outlook profile and re-enable cached mode',
  );
  const chip = first
    .locator('p.text')
    .getByRole('button', { name: `Source: DC-1042, ${dc1042['title']}`, exact: true });
  await expect(chip).toBeVisible();
  await expect(page.getByRole('button', { name: 'Send' })).toBeVisible(); // the answer finished

  // Open the cited ticket with the keyboard; the panel shows its resolution from the data.
  await chip.focus();
  await page.keyboard.press('Enter');
  const panel = page.getByRole('dialog', { name: `DC-1042: ${dc1042['title']}` });
  await expect(panel).toBeVisible();
  await expect(panel).toContainText(dc1042['resolution']);

  // The chat page with the panel open has no serious or critical accessibility violations.
  const axe = await new AxeBuilder({ page }).analyze();
  const serious = axe.violations.filter((v) => v.impact === 'serious' || v.impact === 'critical');
  expect(serious.map((v) => `${v.id}: ${v.help} (${v.nodes.length} nodes)`)).toEqual([]);

  // Esc closes the panel and returns focus to the chip that opened it.
  await page.keyboard.press('Escape');
  await expect(panel).toBeHidden();
  await expect(chip).toBeFocused();

  // A second question streams through the dev server's proxy: its first text is on the page while the answer is
  // still going (it never ends by itself), so the proxy does not buffer the stream.
  await box.focus();
  await page.keyboard.type(STOPPED_QUESTION);
  await page.keyboard.press('Enter');
  const second = page.locator('app-answer-view').nth(1);
  const stop = page.getByRole('button', { name: 'Stop' });
  await expect(second.locator('p.text')).toContainText(STOPPED_TEXT);
  await expect(stop).toBeVisible();

  // Stop ends it as cancelled, keeping the text that arrived.
  await stop.focus();
  await page.keyboard.press('Enter');
  await expect(second.getByText('Stopped.')).toBeVisible();
  await expect(second.locator('p.text')).toContainText(STOPPED_TEXT);
  await expect(page.getByRole('status')).toHaveText('The answer was stopped.');
  await expect(stop).toBeHidden();
});

import { defineConfig, devices } from '@playwright/test';

/**
 * The one end-to-end test (e2e/answer.spec.ts): the real app through the dev server's proxy, against the real API in
 * tests/PastFix.E2EHost (a Testcontainers database and a scripted chat model, never OpenRouter). Needs Docker.
 * Both servers are started fresh for every run, so a dev server or API already running is never tested by mistake.
 */
export default defineConfig({
  testDir: './e2e',
  forbidOnly: !!process.env['CI'],
  retries: 0,
  workers: 1,
  reporter: process.env['CI'] ? [['list'], ['html', { open: 'never' }]] : 'list',
  use: {
    baseURL: 'http://localhost:4200',
    trace: 'retain-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
  webServer: [
    {
      command: 'dotnet run --project ../tests/PastFix.E2EHost',
      url: 'http://localhost:5181/api/health',
      // The first run builds the host and pulls the Postgres image.
      timeout: 300_000,
      reuseExistingServer: false,
      stdout: 'pipe',
      gracefulShutdown: { signal: 'SIGTERM', timeout: 10_000 },
    },
    {
      command: 'npm start -- --configuration e2e --port 4200',
      url: 'http://localhost:4200',
      timeout: 180_000,
      reuseExistingServer: false,
      gracefulShutdown: { signal: 'SIGTERM', timeout: 5_000 },
    },
  ],
});

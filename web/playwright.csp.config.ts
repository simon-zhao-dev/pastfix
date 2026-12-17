import { defineConfig, devices } from '@playwright/test';

/**
 * The CSP check (csp/csp.spec.ts): the production build with the headers write-web-config.sh generates. Run
 * `npm run test:csp`, which builds, writes the config and runs this. Offline; no API, no Docker.
 */
export default defineConfig({
  testDir: './csp',
  forbidOnly: !!process.env['CI'],
  retries: 0,
  workers: 1,
  reporter: 'list',
  use: { baseURL: 'http://localhost:4300' },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
  webServer: {
    command: 'node csp/serve-dist.mjs',
    url: 'http://localhost:4300',
    reuseExistingServer: false,
  },
});

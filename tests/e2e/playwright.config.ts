import { defineConfig, devices } from '@playwright/test';
import * as os from 'os';
import * as path from 'path';
import * as fs from 'fs';

// Browser end-to-end tests of the web host (src/Spiga.Web).
//
// By default the suite starts its own Spiga.Web on a brand new application
// database (a temporary SQLite file), so the first test sees the first-run
// setup page. The production data come from database/spiga_dashboards.db,
// as on a dev PC. Point SPIGA_E2E_BASE_URL at a running host to skip the
// start (that host must then be on an empty application database).
//
// The tests share one application database and run one after the other:
// the setup project creates the administrator, the others depend on it.
const port = Number(process.env.SPIGA_E2E_PORT ?? 5199);
const external = process.env.SPIGA_E2E_BASE_URL;
const baseURL = external ?? `http://127.0.0.1:${port}`;
// Set once in the main process; the workers inherit them (70-redeploy
// starts a second host on the same database and keys).
if (!process.env.SPIGA_E2E_APPDB) {
  process.env.SPIGA_E2E_APPDB = path.join(os.tmpdir(), `spiga-e2e-${process.pid}.db`);
  process.env.SPIGA_E2E_KEYS = path.join(os.tmpdir(), `spiga-e2e-${process.pid}-keys`);
  for (const suffix of ['', '-wal', '-shm'])
    fs.rmSync(process.env.SPIGA_E2E_APPDB + suffix, { force: true });
  fs.rmSync(process.env.SPIGA_E2E_KEYS, { recursive: true, force: true });
}
const appDb = process.env.SPIGA_E2E_APPDB;
const keys = process.env.SPIGA_E2E_KEYS!;

export default defineConfig({
  testDir: './specs',
  fullyParallel: false,
  workers: 1,
  retries: process.env.CI ? 1 : 0,
  timeout: 60_000,
  expect: { timeout: 10_000 },
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL,
    locale: 'fr-FR',
    timezoneId: 'Africa/Tunis',
    trace: 'off',
    screenshot: 'only-on-failure',
  },
  projects: [
    { name: 'setup', testMatch: /00-setup\.spec\.ts/, use: { ...devices['Desktop Chrome'] } },
    { name: 'desktop', testIgnore: /00-setup\.spec\.ts/, dependencies: ['setup'], use: { ...devices['Desktop Chrome'], viewport: { width: 1440, height: 900 } } },
  ],
  webServer: external ? undefined : {
    command: 'dotnet run --project ../../src/Spiga.Web',
    url: `${baseURL}/_content/Spiga.UI/spiga.css`,
    timeout: 240_000,
    reuseExistingServer: false,
    stdout: 'ignore',
    stderr: 'pipe',
    env: {
      ASPNETCORE_ENVIRONMENT: 'Development',
      ASPNETCORE_URLS: baseURL,
      Spiga__AppDatabase__SqliteFile: appDb,
      Spiga__DataProtection__KeysFolder: keys,
    },
  },
});

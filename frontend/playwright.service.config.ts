import { defineConfig } from '@playwright/test';

export default defineConfig({
  testDir: './e2e-service',
  workers: 1,
  timeout: 180000,
  retries: 0,
  reporter: [
    ['list'],
    ['html', { outputFolder: '../output/playwright/service-e2e/report', open: 'never' }],
  ],
  outputDir: '../output/playwright/service-e2e/results',
  use: {
    baseURL: process.env['E2E_BASE_URL'],
    trace: 'retain-on-failure',
    screenshot: 'only-on-failure',
  },
});

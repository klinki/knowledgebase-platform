import {
  test,
  expect,
  request,
  chromium,
  type APIRequestContext,
  type Page,
} from '@playwright/test';
import { execFileSync } from 'node:child_process';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const root = resolve(process.cwd(), '..');
const baseUrl = process.env['E2E_BASE_URL']!;
const aiUrl = process.env['E2E_AI_URL']!;
const password = 'Validation1234!';
const ownerEmail = 'cluster@sentinel.test';
let topicId = '';
let captureIds: string[] = [];

interface Topic {
  id: string;
  title: string;
  updatedAt: string;
  memberCount: number;
}
interface AiCounts {
  insight: number;
  embedding: number;
  cluster: number;
  assistant: number;
}

interface ExtensionResult {
  success: boolean;
  error?: string;
  data?: { content: { text: string } };
  extractedText?: string;
}

declare const chrome: {
  tabs: {
    query(
      query: Record<string, unknown>,
    ): Promise<Array<{ id?: number; url?: string; title?: string }>>;
  };
  runtime: { sendMessage(message: Record<string, unknown>): Promise<ExtensionResult> };
};

async function authenticated(email: string): Promise<APIRequestContext> {
  const client = await request.newContext({ baseURL: baseUrl });
  expect((await client.post('/api/auth/login', { data: { email, password } })).status()).toBe(200);
  return client;
}
async function createOwner(): Promise<void> {
  const admin = await authenticated('admin@sentinel.test');
  const invitation = await admin.post('/api/auth/invitations', {
    data: { email: ownerEmail, displayName: 'Cluster Owner', role: 'member' },
  });
  expect(invitation.status()).toBe(201);
  const guest = await request.newContext({ baseURL: baseUrl });
  expect(
    (
      await guest.post('/api/auth/invitations/accept', {
        data: {
          token: (await invitation.json()).token,
          displayName: 'Cluster Owner',
          password,
        },
      })
    ).status(),
  ).toBe(201);
  await guest.dispose();
  await admin.dispose();
}
async function login(page: Page, email: string): Promise<void> {
  await page.goto('/login');
  await page.locator('input[type=email]').fill(email);
  await page.locator('input[type=password]').fill(password);
  await page.getByRole('button', { name: 'Sign In', exact: true }).click();
  await expect(page).toHaveURL(/\/dashboard/);
}
async function completed(client: APIRequestContext, id: string): Promise<void> {
  await expect
    .poll(async () => (await (await client.get(`${baseUrl}/api/v1/capture/${id}`)).json()).status, {
      timeout: 90000,
      intervals: [500, 1000],
    })
    .toBe('Completed');
}
async function topics(client: APIRequestContext): Promise<Topic[]> {
  return (await client.get('/api/v1/clusters')).json();
}
async function counts(): Promise<AiCounts> {
  return (await fetch(`${aiUrl}/counts`)).json();
}
function jobState(jobId: string): string {
  if (!/^\d+$/.test(jobId)) throw new Error('Unexpected Hangfire job ID');
  return execFileSync(
    'docker',
    [
      'compose',
      '-p',
      process.env['E2E_COMPOSE_PROJECT']!,
      '-f',
      join(root, 'deploy/docker-compose.e2e.yml'),
      'exec',
      '-T',
      'postgres',
      'psql',
      '-U',
      'postgres',
      '-d',
      'sentinel_e2e',
      '-tAc',
      `SELECT statename FROM hangfire.job WHERE id = ${jobId}`,
    ],
    { encoding: 'utf8' },
  ).trim();
}

test.describe.configure({ mode: 'serial' });

test('browser capture commits labels and completes through the real ingestion worker', async ({
  page,
}) => {
  await login(page, 'admin@sentinel.test');
  await page.goto('/captures/new');
  await page.locator('#contentType').selectOption('Note');
  await page.locator('#rawContent').fill('GPU infrastructure browser capture for validation.');
  await page.locator('#tags').fill('validation');
  if ((await page.getByPlaceholder('Category', { exact: true }).count()) === 0)
    await page.getByRole('button', { name: '+ Add label' }).click();
  await page.getByPlaceholder('Category', { exact: true }).first().fill('Source');
  await page.getByPlaceholder('Value', { exact: true }).first().fill('Manual');
  const accepted = page.waitForResponse(
    (response) =>
      response.url().endsWith('/api/v1/capture') && response.request().method() === 'POST',
  );
  await page.getByRole('button', { name: 'Create Capture', exact: true }).click();
  const response = await accepted;
  expect(response.status()).toBe(202);
  const id = (await response.json()).id;
  await completed(page.request, id);
  await page.goto(`/captures/${id}`);
  await expect(page.locator('main')).toContainText('GPU infrastructure');
  await expect(page.locator('main')).toContainText('Source: Manual');
});

test('an early import rebuild catches up automatically and unchanged topics retain identity and metadata', async () => {
  await createOwner();
  const admin = await authenticated('admin@sentinel.test');
  const owner = await authenticated(ownerEmail);
  expect((await admin.post('/api/v1/admin/processing/pause')).status()).toBe(200);
  const bulk = await owner.post('/api/v1/capture/bulk', {
    data: Array.from({ length: 6 }, (_item, index) => ({
      sourceUrl: `https://example.test/gpu/${index}`,
      contentType: 'Note',
      rawContent: `GPU infrastructure validation item ${index}`,
      metadata: JSON.stringify({ deferClustering: true }),
      tags: ['gpu'],
      labels: [{ category: 'Source', value: 'Import' }],
    })),
  });
  expect(bulk.status()).toBe(202);
  captureIds = (await bulk.json()).map((item: { id: string }) => item.id);
  const early = await owner.post('/api/v1/clusters/rebuild');
  expect(early.status()).toBe(202);
  const earlyJob = (await early.json()).jobId;
  await expect.poll(() => jobState(earlyJob), { timeout: 45000 }).toBe('Succeeded');
  expect(await topics(owner)).toEqual([]);
  expect((await admin.post('/api/v1/admin/processing/resume')).status()).toBe(200);
  for (const id of captureIds) await completed(owner, id);
  await expect.poll(async () => (await topics(owner)).length, { timeout: 100000 }).toBe(1);
  await expect
    .poll(async () => (await topics(owner))[0]?.title, { timeout: 45000 })
    .toBe('GPU Infrastructure');
  const original = (await topics(owner))[0];
  topicId = original.id;
  const before = await counts();
  const rebuild = await owner.post('/api/v1/clusters/rebuild');
  expect(rebuild.status()).toBe(202);
  const rebuildJob = (await rebuild.json()).jobId;
  await expect.poll(() => jobState(rebuildJob), { timeout: 45000 }).toBe('Succeeded');
  const after = await counts();
  expect((await topics(owner))[0]).toMatchObject({
    id: original.id,
    title: original.title,
    updatedAt: original.updatedAt,
  });
  expect(after.cluster).toBe(before.cluster);
  expect(after.embedding).toBe(before.embedding);
  expect((await owner.get(`/api/v1/clusters/${original.id}`)).status()).toBe(200);
  await owner.dispose();
  await admin.dispose();
});

test('real topic navigation and scoped search enforce owner isolation', async ({ page }) => {
  await login(page, ownerEmail);
  await page.goto(`/topics/${topicId}`);
  await expect(page.locator('.member-card')).toHaveCount(6);
  await page.goto(`/search?topicId=${topicId}`);
  await page.locator('#search-query').fill('GPU infrastructure');
  const submitted = page.waitForRequest(
    (request) => request.url().endsWith('/api/v1/search') && request.method() === 'POST',
  );
  await page.getByRole('button', { name: 'Search', exact: true }).click();
  expect((await submitted).postDataJSON().topicClusterId).toBe(topicId);
  await expect(page.locator('.result-card')).toHaveCount(6);
  await page.locator('.result-card').first().click();
  await expect(page).toHaveURL(/\/captures\/[0-9a-f-]+/);
  await expect(page.locator('main')).toContainText('GPU infrastructure');
  const admin = await authenticated('admin@sentinel.test');
  expect((await admin.get(`/api/v1/capture/${captureIds[0]}`)).status()).toBe(404);
  expect((await admin.get(`/api/v1/clusters/${topicId}`)).status()).toBe(404);
  await admin.dispose();
});

test('assistant search and explicit delete cancellation preserve all captures', async ({
  page,
}) => {
  await login(page, ownerEmail);
  await page.goto('/assistant');
  await page.locator('#assistant-input').fill('Search captures for GPU infrastructure');
  await page.getByRole('button', { name: 'Send', exact: true }).click();
  await expect(page.locator('.result-set .count').last()).toContainText('6 results');
  await page.locator('#assistant-input').fill('Delete these');
  await page.getByRole('button', { name: 'Send', exact: true }).click();
  await expect(page.locator('.pending-card')).toContainText('6');
  await page.getByRole('button', { name: 'Cancel', exact: true }).click();
  await expect(page.locator('.pending-card')).toHaveCount(0);
  expect(await (await page.request.get(`${baseUrl}/api/v1/capture`)).json()).toHaveLength(6);
});

test('unpacked extension authenticates, extracts an article, and submits a processed capture', async () => {
  const profile = await mkdtemp(join(tmpdir(), 'sentinel-extension-e2e-'));
  const extension = join(root, 'browser-extension/dist');
  const context = await chromium.launchPersistentContext(profile, {
    channel: 'chromium',
    headless: false,
    args: [`--disable-extensions-except=${extension}`, `--load-extension=${extension}`],
  });
  try {
    const worker = context.serviceWorkers()[0] || (await context.waitForEvent('serviceworker'));
    const id = worker.url().split('/')[2];
    const options = await context.newPage();
    await options.goto(`chrome-extension://${id}/options.html`);
    await options.locator('#apiUrl').fill(baseUrl);
    await options.locator('#appUrl').fill(baseUrl);
    await options.locator('#saveBtn').click();
    await expect(options.locator('#status')).toContainText('Settings saved');
    const verificationPage = context.waitForEvent('page');
    await options.locator('#signInBtn').click();
    const verification = await verificationPage;
    await verification.waitForURL(/\/login\?userCode=/);
    await verification.locator('input[type=email]').fill('admin@sentinel.test');
    await verification.locator('input[type=password]').fill(password);
    await verification.getByRole('button', { name: 'Sign In', exact: true }).click();
    await expect(options.locator('#status')).toContainText('Signed in as', { timeout: 20000 });
    const articleUrl = `${aiUrl}/article`;
    const article = await context.newPage();
    await article.goto(articleUrl);
    const captured = await options.evaluate(async (url: string) => {
      const tab = (await chrome.tabs.query({})).find((tab) => tab.url === url)!;
      const extracted = await chrome.runtime.sendMessage({
        type: 'EXTRACT_WEBPAGE_CONTENT',
        data: { tabId: tab.id, url, title: tab.title },
      });
      if (!extracted.success || !extracted.data) return extracted;
      const saved = await chrome.runtime.sendMessage({
        type: 'SAVE_WEBPAGE',
        data: extracted.data,
      });
      return { ...saved, extractedText: extracted.data.content.text };
    }, articleUrl);
    expect(captured.success).toBe(true);
    expect(captured.extractedText).toContain('GPU infrastructure');
    const admin = await authenticated('admin@sentinel.test');
    const captures = await (await admin.get('/api/v1/capture')).json();
    const imported = captures.find(
      (capture: { sourceUrl: string }) => capture.sourceUrl === articleUrl,
    );
    expect(imported).toBeTruthy();
    await completed(admin, imported.id);
    await admin.dispose();
  } finally {
    await context.close();
    await rm(profile, { recursive: true, force: true });
  }
});

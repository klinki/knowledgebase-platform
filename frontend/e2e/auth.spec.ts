import { test, expect } from '@playwright/test';

async function mockAuth(
  page: import('@playwright/test').Page,
  options?: { displayName?: string; initiallyAuthenticated?: boolean },
) {
  let authenticated = options?.initiallyAuthenticated ?? false;
  const displayName = options?.displayName ?? 'test';
  const user = {
    id: 'user-1',
    email: `${displayName}@example.com`,
    displayName,
    role: 'member',
  };

  await page.route('**/api/auth/me', async (route) => {
    if (authenticated) {
      await route.fulfill({ json: user });
      return;
    }

    await route.fulfill({ status: 401, body: '' });
  });

  await page.route('**/api/auth/login', async (route) => {
    authenticated = true;
    await route.fulfill({ json: user });
  });

  await page.route('**/api/auth/logout', async (route) => {
    authenticated = false;
    await route.fulfill({ status: 204, body: '' });
  });
}

async function mockDashboardOverview(page: import('@playwright/test').Page) {
  await page.route('**/api/v1/dashboard/overview', async (route) => {
    await route.fulfill({
      json: {
        recentCaptures: [
          {
            id: 'capture-1',
            title: 'DeepSeek-V3 Technical Report',
            sourceUrl: 'https://example.com/deepseek',
            capturedAt: '2026-03-01T12:00:00Z',
            status: 'Completed',
            tags: ['ai', 'research'],
            summary: null,
            similarity: null,
          },
        ],
        topTags: [{ id: 'tag-1', name: 'ai', count: 3, lastUsedAt: '2026-03-01T12:00:00Z' }],
        stats: {
          totalCaptures: 1,
          activeTags: 1,
        },
      },
    });
  });
}

async function mockTags(page: import('@playwright/test').Page) {
  await page.route('**/api/v1/tags', async (route) => {
    await route.fulfill({
      json: [{ id: 'tag-1', name: 'ai', count: 3, lastUsedAt: '2026-03-01T12:00:00Z' }],
    });
  });
}

test.describe('Authentication Flow', () => {
  test('should redirect to login when not authenticated', async ({ page }) => {
    await mockAuth(page);
    await page.goto('/dashboard');
    await expect(page).toHaveURL(/.*login\?returnUrl=%2Fdashboard/);
  });

  test('should successfully log in and redirect to dashboard', async ({ page }) => {
    await mockAuth(page);
    await mockDashboardOverview(page);
    await page.goto('/login');

    await page.fill('input[type="email"]', 'test@example.com');
    await page.fill('input[type="password"]', 'password123');

    await page.click('button[type="submit"]');

    await expect(page).toHaveURL(/.*dashboard/);
    await expect(page.locator('h1')).toContainText('Sentinel Vault');
  });

  test('should show correct user info in sidebar after login', async ({ page }) => {
    await mockAuth(page, { displayName: 'david' });
    await mockDashboardOverview(page);
    await page.goto('/login');
    await page.fill('input[type="email"]', 'david@sentinel.ai');
    await page.fill('input[type="password"]', 'securepass');
    await page.click('button[type="submit"]');

    await expect(page.locator('.user-name')).toContainText('david');
  });

  test('should restore an existing session on a protected route', async ({ page }) => {
    await mockAuth(page, { displayName: 'restored', initiallyAuthenticated: true });
    await mockDashboardOverview(page);

    await page.goto('/dashboard');

    await expect(page).toHaveURL(/.*dashboard/);
    await expect(page.locator('.user-name')).toContainText('restored');
  });

  test('should return to the originally requested route after login', async ({ page }) => {
    await mockAuth(page);
    await mockTags(page);

    await page.goto('/tags');
    await expect(page).toHaveURL(/.*login\?returnUrl=%2Ftags/);

    await page.fill('input[type="email"]', 'test@example.com');
    await page.fill('input[type="password"]', 'password123');
    await page.click('button[type="submit"]');

    await expect(page).toHaveURL(/.*tags/);
    await expect(page.locator('h1')).toContainText('Tags Vault');
  });

  test('should redirect to login when a protected API request returns 401', async ({ page }) => {
    await mockAuth(page, { initiallyAuthenticated: true });
    await mockDashboardOverview(page);

    await page.route('**/api/v1/search', async (route) => {
      await route.fulfill({ status: 401, body: '' });
    });

    await page.route('**/api/v1/tags', (route) => route.fulfill({ json: [] }));
    await page.route('**/api/v1/labels', (route) => route.fulfill({ json: [] }));
    await page.goto('/search');
    await page.fill('#search-query', 'trigger unauthorized');
    await page.getByRole('button', { name: 'Search', exact: true }).click();

    await expect(page).toHaveURL(/.*login\?returnUrl=%2Fsearch/);
  });
});

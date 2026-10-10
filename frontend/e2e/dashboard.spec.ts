import { test, expect } from '@playwright/test';

async function mockAuthenticatedSession(page: import('@playwright/test').Page) {
  let authenticated = false;
  const user = {
    id: 'user-1',
    email: 'test@example.com',
    displayName: 'test',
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

  await page.route('**/api/v1/dashboard/overview', async (route) => {
    await route.fulfill({
      json: {
        recentCaptures: [
          {
            id: '1',
            title: 'DeepSeek-V3 Technical Report',
            sourceUrl: 'https://example.com/deepseek',
            capturedAt: '2026-03-01T12:00:00Z',
            status: 'Completed',
            tags: ['ai', 'research'],
            summary: null,
            similarity: null,
          },
          {
            id: '2',
            title: 'Angular Signals Guide',
            sourceUrl: 'https://example.com/signals',
            capturedAt: '2026-02-28T12:00:00Z',
            status: 'Pending',
            tags: ['angular'],
            summary: null,
            similarity: null,
          },
          {
            id: '3',
            title: 'Playwright Mocking',
            sourceUrl: 'https://example.com/mocking',
            capturedAt: '2026-02-27T12:00:00Z',
            status: 'Completed',
            tags: ['testing'],
            summary: null,
            similarity: null,
          },
        ],
        topicClusters: [
          {
            id: 'topic-1',
            title: 'AI Infrastructure',
            description: 'Serving and deployment notes.',
            keywords: ['ai', 'infra', 'ops'],
            memberCount: 3,
            updatedAt: '2026-03-01T12:00:00Z',
            representativeInsights: [
              {
                captureId: '1',
                processedInsightId: 'insight-1',
                title: 'DeepSeek-V3 Technical Report',
                summary: 'A focused summary of the DeepSeek technical report.',
                sourceUrl: 'https://example.com/deepseek',
              },
            ],
            suggestedLabel: { category: 'Topic', value: 'AI Infrastructure' },
          },
        ],
        topTags: [
          { id: 'tag-1', name: 'ai', count: 3, lastUsedAt: '2026-03-01T12:00:00Z' },
          { id: 'tag-2', name: 'angular', count: 2, lastUsedAt: '2026-02-28T12:00:00Z' },
        ],
        stats: {
          totalCaptures: 3,
          activeTags: 2,
        },
      },
    });
  });

  await page.route('**/api/v1/tags', async (route) => {
    await route.fulfill({
      json: [
        { id: 'tag-1', name: 'ai', count: 3, lastUsedAt: '2026-03-01T12:00:00Z' },
        { id: 'tag-2', name: 'angular', count: 2, lastUsedAt: '2026-02-28T12:00:00Z' },
      ],
    });
  });

  await page.route('**/api/v1/clusters/topic-1?**', async (route) => {
    await route.fulfill({
      json: {
        id: 'topic-1',
        title: 'AI Infrastructure',
        description: 'Serving and deployment notes.',
        keywords: ['ai', 'infra', 'ops'],
        memberCount: 3,
        updatedAt: '2026-03-01T12:00:00Z',
        suggestedLabel: { category: 'Topic', value: 'AI Infrastructure' },
        members: [
          {
            captureId: '1',
            processedInsightId: 'insight-1',
            title: 'DeepSeek-V3 Technical Report',
            summary: 'A focused summary of the DeepSeek technical report.',
            sourceUrl: 'https://example.com/deepseek',
            rank: 1,
            similarityToCentroid: 0.98,
            tags: ['ai', 'research'],
            labels: [],
          },
        ],
      },
    });
  });
}

test.describe('Dashboard and Search', () => {
  test.beforeEach(async ({ page }) => {
    await mockAuthenticatedSession(page);

    await page.route('**/api/v1/labels', (route) => route.fulfill({ json: [] }));
    await page.route('**/api/v1/search', async (route) => {
      const query = route.request().postDataJSON()?.query ?? '';
      const items = query.includes('NonExistent')
        ? []
        : [
            {
              id: 'insight-1',
              captureId: '1',
              title: 'DeepSeek-V3 Technical Report',
              sourceUrl: 'https://example.com/deepseek',
              summary: 'A focused summary.',
              processedAt: '2026-03-01T12:00:00Z',
              similarity: 0.98,
              tags: ['ai'],
              labels: [],
            },
          ];
      await route.fulfill({ json: { items, totalCount: items.length, page: 1, pageSize: 20 } });
    });

    // Perform login before each dashboard test
    await page.goto('/login');
    await page.fill('input[type="email"]', 'test@example.com');
    await page.fill('input[type="password"]', 'password');
    await page.click('button[type="submit"]');
    await expect(page).toHaveURL(/.*dashboard/);
  });

  test('should display recent knowledge items', async ({ page }) => {
    const items = page.locator('.knowledge-item');
    await expect(items).toHaveCount(3);
  });

  test('should search from the dedicated search page', async ({ page }) => {
    await page.getByRole('link', { name: 'Open search', exact: true }).click();
    await expect(page).toHaveURL(/\/search/);
    await page.locator('#search-query').fill('DeepSeek');
    await page.getByRole('button', { name: 'Search', exact: true }).click();
    await expect(page.locator('.result-card')).toHaveCount(1);
    await expect(page.locator('.result-card')).toContainText('DeepSeek-V3');
  });

  test('should link search results to their capture detail', async ({ page }) => {
    await page.goto('/search');
    await page.locator('#search-query').fill('DeepSeek');
    await page.getByRole('button', { name: 'Search', exact: true }).click();
    await expect(page.locator('.result-card')).toHaveCount(1);
    await expect(page.locator('.result-card')).toHaveAttribute('href', '/captures/1');
    await page.locator('.result-card').click();
    await expect(page).toHaveURL(/\/captures\/1$/);
  });

  test('should show empty search results', async ({ page }) => {
    await page.goto('/search');
    await page.locator('#search-query').fill('NonExistentItemXYZ');
    await page.getByRole('button', { name: 'Search', exact: true }).click();
    await expect(page.locator('.result-card')).toHaveCount(0);
    await expect(page.locator('.empty-state')).toContainText('No');
  });

  test('should show dashboard error state when overview loading fails', async ({ page }) => {
    await page.route('**/api/v1/dashboard/overview', async (route) => {
      await route.fulfill({ status: 500, body: '' });
    });

    await page.reload();

    await expect(page.locator('.list-section .empty-state')).toContainText(
      'Dashboard data could not be loaded.',
    );
  });

  test('should navigate from the dashboard topics section to a topic detail page', async ({
    page,
  }) => {
    await expect(page.locator('.topics-section')).toContainText('AI Infrastructure');
    await page.click('.topic-title-link');

    await expect(page).toHaveURL(/.*topics\/topic-1/);
    await expect(page.locator('h1')).toContainText('Topic');
    await expect(page.locator('.member-card')).toContainText('DeepSeek-V3 Technical Report');
  });

  test('should show an empty topics state when no clusters are available', async ({ page }) => {
    await page.route('**/api/v1/dashboard/overview', async (route) => {
      await route.fulfill({
        json: {
          recentCaptures: [],
          topicClusters: [],
          topTags: [],
          stats: {
            totalCaptures: 0,
            activeTags: 0,
          },
        },
      });
    });

    await page.reload();

    await expect(page.locator('.topics-section .empty-state')).toContainText(
      'No topic groups available yet.',
    );
  });

  test('should navigate to tags page via sidebar', async ({ page }) => {
    await page.click('a[routerLink="/tags"]');
    await expect(page).toHaveURL(/.*tags/);
    await expect(page.locator('h1')).toContainText('Tags Vault');
  });

  test('should show empty and error states on the tags page', async ({ page }) => {
    await page.route('**/api/v1/tags', async (route) => {
      await route.fulfill({ json: [] });
    });

    await page.click('a[routerLink="/tags"]');
    await expect(page.locator('.empty-state')).toContainText('No tags yet.');

    await page.route('**/api/v1/tags', async (route) => {
      await route.fulfill({ status: 500, body: '' });
    });

    await page.reload();
    await expect(page.locator('.empty-state')).toContainText('Tag summaries could not be loaded.');
  });
});

const { test, expect } = require('@playwright/test');

test('AI sessions widget identifies GitHub Copilot CLI sessions', async ({ page }) => {
  await page.goto('/panel/');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({
      night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en' },
      pages: [{ id: 'one', title: 'One', widgets: [{ id: 's', type: 'sessions', x: 0, y: 0, w: 7, h: 6, options: {} }] }],
    }));
  });
  await page.reload();
  await page.evaluate(async () => {
    const { D, emit } = await import('/panel/main.js');
    window.onAppPause(true);
    D.work = {
      sessions: [{
        id: 'copilot-cli:session-1', tool: 'copilot-cli', name: 'phonebox-sess',
        project: 'phonebox', status: 'waiting', waitingFor: 'permission',
        since: Date.now() - 10_000, startedAt: Date.now() - 120_000, model: 'gpt-6',
      }],
      github: { user: null, notifications: 0, reviewRequests: [], myPrs: [], error: null },
    };
    emit('work');
  });

  const row = page.locator('button.sess');
  await expect(row).toHaveCount(1);
  await expect(row.locator('.tl.copilot-cli')).toHaveText('⌘');
  await row.click();
  await expect(page.getByRole('dialog').locator('.session-panel-head')).toContainText('GitHub Copilot CLI');
});

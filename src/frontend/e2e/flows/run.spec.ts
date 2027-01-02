import { expect, runStatus, runTimeout, test } from '../support/test.ts';

test('open a pipeline, trigger a run and follow it to its step logs', async ({
  page,
  api,
}) => {
  const pipeline = await api.newPipeline('trigger');
  await api.setSecret(pipeline, 'FIXTURE_SECRET', 'set');

  await page.goto('/');
  await page.getByRole('link', { name: pipeline.name, exact: true }).click();
  await page.getByRole('button', { name: 'Trigger' }).click();
  await page.getByLabel('message').fill('from the browser');
  await page.getByRole('button', { name: 'Run', exact: true }).click();

  await expect(page.getByRole('heading', { name: 'Run #1' })).toBeVisible();
  await expect(runStatus(page)).toHaveText('succeeded', runTimeout);

  await page.locator('[data-step="consume"]').click();
  await expect(page.locator('step-sheet')).toContainText('from the browser');

  await page.locator('[data-step="produce"]').click();
  await expect(page.locator('step-sheet h3')).toHaveText('produce');
  await page.getByRole('link', { name: 'Logs' }).click();
  await expect(page.getByRole('heading', { name: 'produce' })).toBeVisible();
  await expect(page.locator('log-pane')).toContainText('produced the message');

  await page.getByRole('link', { name: pipeline.name }).click();
  await page.getByRole('link', { name: 'Runs', exact: true }).click();
  const row = page.getByRole('row', { name: /#1/ });
  await expect(row).toContainText('succeeded');
  await expect(row).toContainText('manual');
});

test("trigger a run again from its page, with the form filled in from the run's input", async ({
  page,
  api,
}) => {
  const pipeline = await api.newPipeline('again');
  const run = await api.startRun(pipeline, { message: 'first' });

  await page.goto(`/pipeline/${pipeline.id}/run/${run}`);
  await page.getByRole('link', { name: 'Trigger again' }).click();
  await expect(page.getByLabel('message')).toHaveValue('first');
  await page.getByLabel('message').fill('second');
  await page.getByRole('button', { name: 'Run', exact: true }).click();

  await expect(page.getByRole('heading', { name: `Run #${run + 1}` })).toBeVisible();
  await expect(page.locator('.line')).toContainText(`rerun of #${run}`);
  await expect(page.locator('.status')).toContainText('second');
});

test('a failed step says why, and rerunning it after the fix finishes the run', async ({
  page,
  api,
}) => {
  const pipeline = await api.newPipeline('fix');
  const run = await api.startRun(pipeline);

  await page.goto(`/pipeline/${pipeline.id}/run/${run}`);
  await expect(runStatus(page)).toHaveText('failed', runTimeout);
  await page.locator('[data-step="consume"]').click();
  await expect(page.locator('step-sheet')).toContainText(
    "the handler threw (exit 1): step 'consume' failed: secret FIXTURE_SECRET is not set (the harness reads it from the environment variable FIXTURE_SECRET)",
  );

  await page.getByRole('link', { name: pipeline.name }).click();
  await page.getByRole('link', { name: 'Secrets', exact: true }).click();
  const secret = page.locator('.row', { hasText: 'FIXTURE_SECRET' });
  await expect(secret).toContainText('used by consume');
  await expect(secret).toContainText('not set');
  await secret.getByRole('button', { name: 'Set' }).click();
  await secret.getByPlaceholder('Value').fill('now set');
  await secret.getByRole('button', { name: 'Save' }).click();
  await expect(secret.locator('.state')).toHaveText('set');

  await page.goBack();
  await page.goBack();
  await expect(page.locator('step-sheet h3')).toHaveText('consume');
  await page.getByRole('button', { name: 'Rerun', exact: true }).click();
  await expect(runStatus(page)).toHaveText('succeeded', runTimeout);
  await expect(page.getByRole('tab', { name: '@1 failed' })).toBeVisible();
  await expect(page.getByRole('tab', { name: '@2 succeeded' })).toBeVisible();
});

test('a blocked step holds a run until it is unblocked', async ({ page, api }) => {
  const pipeline = await api.newPipeline('block');
  await api.setSecret(pipeline, 'FIXTURE_SECRET', 'set');

  await page.goto(`/pipeline/${pipeline.id}`);
  await page.locator('[data-step="consume"]').click();
  await page.getByRole('button', { name: 'Block', exact: true }).click();
  await expect(page.locator('step-sheet .pill')).toHaveText('blocked');
  await page.getByRole('button', { name: 'Trigger' }).click();
  await page.getByRole('button', { name: 'Run', exact: true }).click();

  await expect(page.getByText('Held before')).toHaveText(
    'Held before consume: the step is blocked. Unblock it on the pipeline page to let the run continue.',
    runTimeout,
  );
  await expect(runStatus(page)).toHaveText('running');

  await page.locator('[data-step="consume"]').click();
  await page.getByRole('button', { name: 'Rerun', exact: true }).click();
  await expect(page.getByRole('alert')).toContainText(
    "Step 'consume' is blocked; unblock it first.",
  );

  await page.getByRole('link', { name: 'pipeline page' }).click();
  await page.locator('[data-step="consume"]').click();
  await expect(page.locator('step-sheet')).toContainText(
    'Holding #1. Unblock to let it continue.',
  );
  await page.getByRole('button', { name: 'Unblock' }).click();
  await page.locator('step-sheet').getByRole('link', { name: '#1' }).first().click();
  await expect(runStatus(page)).toHaveText('succeeded', runTimeout);
});

test('pause a deploying run, see it wait at the barrier, and unpause it from the run list', async ({
  page,
  api,
}) => {
  const pipeline = await api.newPipeline('pause');
  await api.setSecret(pipeline, 'FIXTURE_SECRET', 'set');
  const run = await api.startRun(pipeline, { holdSeconds: 20 });

  await page.goto(`/pipeline/${pipeline.id}/run/${run}`);
  await expect(page.locator('[data-step="produce"]')).toHaveAttribute(
    'aria-label',
    'produce, running',
    runTimeout,
  );
  page.once('dialog', (d) => {
    expect(d.message()).toBe(
      `Pause run #${run}? Stage 1's steps finish, but stage 2 won't start until you unpause it.`,
    );
    void d.accept();
  });
  await page.getByRole('button', { name: 'Pause', exact: true }).click();
  await expect(page.locator('.line .pill.paused')).toHaveText('paused');
  await expect(page.locator('.note', { hasText: 'Paused' })).toContainText(
    "Paused in stage 1: its steps finish, but the run won't promote to stage 2 until it is unpaused.",
  );
  await expect(page.locator('[data-step="consume"]')).toHaveAttribute(
    'aria-label',
    'consume, paused',
  );

  await expect(runStatus(page)).toHaveText('paused', runTimeout);
  await expect(page.locator('.note', { hasText: 'Paused' })).toContainText(
    "Paused after stage 1: stage 1 is done, and the run won't promote to stage 2 until it is unpaused.",
  );

  await page.getByRole('link', { name: pipeline.name }).click();
  await expect(page.locator('.status')).toContainText('1 paused');
  await page.getByRole('link', { name: 'Runs', exact: true }).click();
  const row = page.getByRole('row', { name: new RegExp(`#${run}\\b`) });
  await expect(row.locator('.st')).toHaveText('paused');
  page.once('dialog', (d) => {
    expect(d.message()).toBe(`Unpause run #${run}? It carries on with its next stage.`);
    void d.accept();
  });
  await row.getByRole('button', { name: 'Unpause' }).click();
  await expect(row.locator('.st')).toHaveText('succeeded', runTimeout);
  await expect(row.locator('.pill.paused')).toHaveCount(0);
});

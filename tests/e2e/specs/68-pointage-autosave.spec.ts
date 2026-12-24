import { test, expect } from '@playwright/test';
import { signIn, expectShell, watchErrors } from './helpers';

// The draft of the pointage saves itself once the typing pauses: said on
// screen, the focus where it was, still a draft, still there after a reload.
// Needs the people of 67-keyboard-focus, or adds its own.
test('the pointage draft saves itself without moving the focus', async ({ page }) => {
  test.setTimeout(90_000);
  const errors = watchErrors(page);
  await signIn(page);
  await expectShell(page);
  await page.goto('/admin/personnel');
  await expectShell(page);
  await page.locator('.card', { hasText: 'Importer une liste' }).getByRole('button', { name: 'Ouvrir' }).click();
  await page.fill('#pe-import', ['A', 'B', 'C', 'D'].map(t => `BROUILLON Seul ${t}\t\t${t}\tNettoyage\t`).join('\n'));
  await page.fill('#pe-import-from', new Date(Date.now() - 20 * 86_400_000).toISOString().slice(0, 10));
  await page.click('button:text-is("Vérifier")');
  await page.click('button:text-is("Importer 4 employés")');
  await expect(page.locator('table')).toContainText(['BROUILLON Seul A']);

  await page.goto('/saisie/pointage');
  await expectShell(page);
  const open = async () => {
    await page.click('.seg:text-is("Hier")');
    await expect(page.locator('.seg.on', { hasText: 'Hier' })).toBeVisible();
    // A poste the other specs do not validate.
    await page.locator('.filters .seg', { hasText: 'Nuit' }).click();
    await expect(page.locator('.seg.on', { hasText: 'Nuit' })).toBeVisible();
  };
  await open();
  const present = page.locator('table.pt tbody tr', { hasText: 'BROUILLON Seul' }).first().getByRole('button', { name: '✓ Présent', exact: true });
  await present.focus();
  await page.keyboard.press('Enter');
  await expect(page.locator('.chip', { hasText: 'Changements non enregistrés' })).toBeVisible();
  await expect(page.locator('.pt-save')).toContainText('Brouillon enregistré automatiquement à', { timeout: 25_000 });
  await expect(page.locator('.chip', { hasText: 'Changements non enregistrés' })).toHaveCount(0);
  await expect(page.locator('.chip', { hasText: 'Brouillon, à valider' })).toBeVisible();
  await expect(present).toBeFocused();

  // Nothing left to lose: the browser asks nothing.
  await page.reload();
  await expectShell(page);
  await open();
  await expect(present).toHaveClass(/\bon\b/);
  expect(errors).toEqual([]);
});

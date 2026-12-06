import { test, expect } from '@playwright/test';
import { open } from './helpers';

// The site's own scripts (spiga.js, spiga-chart.js), driven directly in the
// page: the charts receive texts that come from the database (machine,
// product and team names) and must never run them.
test.describe('front-end scripts', () => {
  test('the scripts of the site load and expose their entry points', async ({ page }) => {
    await open(page);
    const api = await page.evaluate(() => ({
      echarts: typeof (window as any).echarts,
      chart: typeof (window as any).spigaChart?.set,
      download: typeof (window as any).spigaDownload,
      print: typeof (window as any).spigaPrint,
    }));
    expect(api).toEqual({ echarts: 'object', chart: 'function', download: 'function', print: 'function' });
  });

  test('chart tooltips show names and values as text, never as HTML', async ({ page }) => {
    let dialog = false;
    page.on('dialog', d => { dialog = true; d.dismiss(); });
    await open(page);
    await page.evaluate(() => {
      const el = document.createElement('div');
      el.id = 'xss-chart';
      el.style.cssText = 'position:fixed;left:0;top:0;width:600px;height:360px;z-index:99999;background:#fff';
      document.body.appendChild(el);
      const spec = {
        cats: ['<img src=x onerror="window.__xss=1">', 'B'],
        min: 0, max: 100, interval: 25, ticks: ['0', '25', '50', '75', '100'], labels: true,
        series: [
          { name: '<img src=x onerror="window.__xss=2">', kind: 'bar', color: '#3987E5', data: [[0, 60, '<b onmouseover="window.__xss=3">60 %</b>'], [1, 40, '40 %']] },
          { name: 'Cible <script>window.__xss=4</script>', kind: 'ref', color: '#E53939', data: [[0, 80, '80 %'], [1, 80, '80 %']] },
        ],
      };
      (window as any).spigaChart.set(el, JSON.stringify(spec));
    });
    const chart = page.locator('#xss-chart');
    await expect(chart.locator('svg').first()).toBeVisible();
    // Hover the first bar: the axis tooltip comes up.
    const box = (await chart.boundingBox())!;
    await page.mouse.move(box.x + box.width * 0.3, box.y + box.height * 0.6);
    await page.waitForTimeout(600);
    await page.mouse.move(box.x + box.width * 0.32, box.y + box.height * 0.62);
    await page.waitForTimeout(600);

    const tooltip = await page.evaluate(() => {
      const tips = Array.from(document.querySelectorAll('#xss-chart div')).filter(d => (d as HTMLElement).innerText.includes('img'));
      return tips.map(t => ({ text: (t as HTMLElement).innerText, html: t.innerHTML }));
    });
    expect(tooltip.length).toBeGreaterThan(0);
    for (const t of tooltip) {
      expect(t.text).toContain('<img src=x');
      expect(t.html).not.toMatch(/<img[^>]+onerror/i);
      expect(t.html).not.toMatch(/<b onmouseover/i);
    }
    expect(await page.locator('#xss-chart img').count()).toBe(0);
    expect(await page.evaluate(() => (window as any).__xss)).toBeUndefined();
    expect(dialog).toBe(false);
  });

  test('a chart can be drawn again with new data and follows the theme', async ({ page }) => {
    const errors: string[] = [];
    page.on('pageerror', e => errors.push(e.message));
    await open(page);
    await page.evaluate(() => {
      const el = document.createElement('div');
      el.id = 'redraw';
      el.style.cssText = 'width:500px;height:300px';
      document.querySelector('.spiga-root:not(#boot)')!.appendChild(el);
      const spec = (n: number) => JSON.stringify({ cats: ['A', 'B', 'C'], min: 0, max: 100, interval: 50, ticks: ['0', '50', '100'],
        series: [{ name: 'TRS', kind: n % 2 ? 'line' : 'bar', color: 'var(--acc)', data: [[0, n, n + ' %'], [1, 50, '50 %'], [2, 70, '70 %']] }] });
      for (let i = 0; i < 10; i++) (window as any).spigaChart.set(el, spec(i * 10));
      document.querySelector('.spiga-root:not(#boot)')!.setAttribute('data-theme', 'dark');
    });
    await page.waitForTimeout(800);
    await expect(page.locator('#redraw svg').first()).toBeVisible();
    expect(errors).toEqual([]);
  });

  test('the chart entry point ignores a missing element', async ({ page }) => {
    await open(page);
    const threw = await page.evaluate(() => {
      try { (window as any).spigaChart.set(null, '{}'); return false; } catch { return true; }
    });
    expect(threw).toBe(false);
  });

  test('a file handed to the browser is downloaded with its name and content', async ({ page }) => {
    await open(page);
    const content = 'Machine;Sacs\nPC01;1240\n';
    const [download] = await Promise.all([
      page.waitForEvent('download'),
      page.evaluate((b64) => (window as any).spigaDownload('absences-retards_20261101-20261130.csv', 'text/csv', b64), Buffer.from(content, 'utf8').toString('base64')),
    ]);
    expect(download.suggestedFilename()).toBe('absences-retards_20261101-20261130.csv');
    const path = await download.path();
    expect(require('fs').readFileSync(path, 'utf8')).toBe(content);
    // The temporary link is removed from the page.
    await page.waitForTimeout(1200);
    expect(await page.locator('a[download]').count()).toBe(0);
  });

  // Formerly onerror= / onclick= attributes, refused by the content security
  // policy: spiga.js now handles the marked elements.
  test('a missing picture gives way to its drawing, and the full-screen button still works', async ({ page }) => {
    await open(page);
    await page.evaluate(() => {
      const span = document.createElement('span');
      span.className = 'motif-art has-file';
      span.id = 'art-test';
      span.innerHTML = '<img data-sp-fallback src="/_content/Spiga.UI/img/does-not-exist.png" alt="" /><svg></svg>';
      document.body.appendChild(span);
      (window as any).__fs = 0;
      (window as any).spigaTv.fullscreen = () => { (window as any).__fs++; };
      const b = document.createElement('button');
      b.setAttribute('data-sp-fullscreen', '');
      b.id = 'fs-test';
      b.innerHTML = '<span>Plein écran</span>';
      document.body.appendChild(b);
    });
    await expect(page.locator('#art-test img')).toHaveCount(0);
    await expect(page.locator('#art-test')).not.toHaveClass(/has-file/);
    await page.locator('#fs-test span').click();
    expect(await page.evaluate(() => (window as any).__fs)).toBe(1);
  });
});

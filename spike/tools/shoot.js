// Throwaway spike tool: render one page to PNG with a chosen locale (Playwright).
// Usage: node out/shoot.js <url> <locale> <out.png>
const { chromium } = require('playwright');

(async () => {
  const [url, locale, out] = process.argv.slice(2);
  const browser = await chromium.launch();
  const ctx = await browser.newContext({
    viewport: { width: 1280, height: 800 },
    locale: locale || 'en-US',
  });
  const page = await ctx.newPage();
  await page.goto(url, { waitUntil: 'load', timeout: 45000 });
  await page.waitForTimeout(2500);
  // Dismiss cookie/consent overlays when present (they dominate the screenshot).
  for (const sel of ['button:has-text("Accept all")', 'button:has-text("Accept")',
                     'button:has-text("Agree")', 'button:has-text("Got it")',
                     'button:has-text("OK")']) {
    try { await page.click(sel, { timeout: 1500 }); break; } catch {}
  }
  await page.waitForTimeout(1200);
  await page.screenshot({ path: out });
  await browser.close();
  console.log('shot:', out);
})().catch((e) => {
  console.error('shoot failed:', e.message);
  process.exit(1);
});
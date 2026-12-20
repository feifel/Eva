// Eva QA harness — screenshots the Blazor maximized view served by Eva.Backend.
// Usage: node qa/run.mjs <outDir> [port]
// Requires: playwright (repo node_modules) with a chromium browser installed.
import { chromium } from 'playwright';

const [,, outDirArg, portArg] = process.argv;
if (!outDirArg) {
    console.error('usage: node qa/run.mjs <outDir> [port]');
    process.exit(2);
}
const port = portArg || '5080';
const url = `http://127.0.0.1:${port}/`;

const browser = await chromium.launch();
try {
    const page = await browser.newPage({ viewport: { width: 1280, height: 800 } });
    await page.goto(url, { waitUntil: 'load', timeout: 20000 });
    await page.waitForSelector('text=Eva — Maximized View', { timeout: 10000 });
    // Sanity: the four tab placeholders must be present.
    for (const tab of ['TODO', 'Work Log', 'Chat', 'Wiki']) {
        await page.waitForSelector(`text=${tab}`, { timeout: 5000 });
    }
    const shot = outDirArg.replace(/\/+$/, '') + '/screenshot.png';
    await page.screenshot({ path: shot, fullPage: true });
    console.log(shot);
} finally {
    await browser.close();
}

const fs = require('fs'), path = require('path'), assert = require('assert');
const { chromium } = require('playwright');
const base = process.env.MONOFLOW_BASE_URL || 'http://127.0.0.1:5196';
const password = process.env.MONOFLOW_BROWSER_PASSWORD;
if (!password) throw Error('Set MONOFLOW_BROWSER_PASSWORD for an isolated test account');
const output = process.env.MONOFLOW_BROWSER_OUTPUT || path.resolve(__dirname, '../../artifacts/auth-boundaries');
(async () => {
  const browser = await chromium.launch({ headless: true, executablePath: process.env.MONOFLOW_BROWSER_EXECUTABLE });
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', e => errors.push(e.message));
  try {
    const anonymous = await page.request.post(base + '/auth/login', { form: { login: 'admin', password }, maxRedirects: 0 });
    assert.equal(anonymous.status(), 400, 'Missing login token must be a client error');
    assert.equal((await page.request.get(base + '/orders', { maxRedirects: 0 })).status(), 302, 'Rejected login must not sign in');
    await page.goto(base + '/login');
    await page.locator('[name=login]').fill('admin');
    await page.locator('[name=password]').fill(password);
    await page.locator('form button').click();
    await page.waitForURL(base + '/');
    await page.locator('.account-menu').waitFor();
    for (const endpoint of ['login', 'logout']) {
      const response = await page.request.post(base + '/auth/' + endpoint, { form: { __RequestVerificationToken: 'invalid', login: 'admin', password }, maxRedirects: 0 });
      assert.equal(response.status(), 400, 'Invalid token for ' + endpoint);
    }
    assert.equal((await page.request.get(base + '/orders', { maxRedirects: 0 })).status(), 200, 'Rejected logout must retain the session');
    await page.locator('.account-menu summary').click();
    await page.locator('form[action="/auth/logout"] button').click();
    await page.waitForURL(base + '/login');
    assert.equal((await page.request.get(base + '/orders', { maxRedirects: 0 })).status(), 302, 'Valid logout must revoke access');
    assert.deepEqual(errors, []);
    fs.mkdirSync(output, { recursive: true });
    fs.writeFileSync(path.join(output, 'result.json'), JSON.stringify({ checks: ['missing login token: 400, no session', 'valid login', 'invalid login/logout tokens: 400, existing session unchanged', 'valid logout revokes access'], errors }, null, 2));
    console.log('PASS auth boundaries: invalid CSRF is 400; valid login/logout work; rejected requests preserve session boundaries');
  } finally { await browser.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; });

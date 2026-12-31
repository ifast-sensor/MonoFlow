// Run against an isolated archived contract with attachment permissions.
const assert = require('node:assert/strict');
const { chromium } = require('playwright');

async function main() {
  const base = process.env.MONOFLOW_BASE_URL;
  const contract = process.env.MONOFLOW_QA_CONTRACT_ID;
  const draft = process.env.MONOFLOW_QA_DRAFT_ID;
  assert.ok(base && contract && draft && process.env.MONOFLOW_BROWSER_PASSWORD);
  const browser = await chromium.launch({ executablePath: process.env.MONOFLOW_BROWSER_EXECUTABLE });
  try {
    const page = await browser.newPage();
    await page.goto(base + '/login');
    await page.getByLabel('登录账号', { exact: true }).fill(process.env.MONOFLOW_BROWSER_USER || 'admin');
    await page.getByLabel('密码', { exact: true }).fill(process.env.MONOFLOW_BROWSER_PASSWORD);
    await page.getByRole('button', { name: '登录', exact: true }).click();
    await page.waitForURL(base + '/');
    for (const width of [1280, 390]) {
      await page.setViewportSize({width, height: 900});
      await page.goto(base + '/contracts/' + contract);
      await page.getByRole('tab', {name: '附件与打印'}).click();
      const panel = page.locator('.attachment-panel');
      const categories = panel.getByLabel('附件类型', {exact: true});
      await categories.waitFor();
      assert.deepEqual(await categories.locator('option').allTextContents(), ['补充协议', '其他']);
      const submit = panel.getByRole('button', {name: '上传附件', exact: true});
      assert.equal(await submit.count(), 0);
      const picker = panel.getByLabel('文件', {exact: true}).first();
      const chooser = page.waitForEvent('filechooser');
      await picker.click();
      const name = 'upload-' + width + '-' + Date.now() + '.pdf';
      await (await chooser).setFiles({name, mimeType: 'application/pdf', buffer: Buffer.from('%PDF-1.7 supplement')});
      const selection = panel.locator('.attachment-upload-selection');
      await selection.getByText(name, {exact: false}).waitFor();
      assert.ok(await selection.getByRole('button', {name:'上传附件'}).isEnabled());
      await submit.click();
      await panel.locator('.attachment-entry').filter({hasText: name}).waitFor();
      assert.equal(await submit.count(), 0);
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    }
    await page.goto(base + '/contracts/' + draft);
    await page.getByRole('tab', {name: '附件与打印'}).click();
    const files = page.locator('.attachment-panel');
    await files.getByRole('button', {name: '替换文件', exact: true}).click();
    const form = files.locator('.attachment-confirm');
    const confirm = form.getByRole('button', {name:'确认替换'});
    assert.ok(await confirm.isDisabled());
    await form.getByLabel('文件', {exact:true}).setInputFiles({name:'replacement.pdf', mimeType:'application/pdf', buffer:Buffer.from('%PDF-1.7 signed')});
    await form.getByText('replacement.pdf', {exact:false}).waitFor();
    assert.ok(await confirm.isDisabled());
    await form.getByLabel('替换原因', {exact:true}).fill('核对双签原件');
    await confirm.click();
    await files.locator('.attachment-entry').filter({hasText:'replacement.pdf'}).waitFor();
    assert.equal(await files.locator('.attachment-entry').count(), 1);
    await files.getByRole('button', {name: '替换文件', exact:true}).waitFor();
    assert.match(await page.locator('.document-header').innerText(), /草稿/);
    console.log('PASS draft file replacement via the document page');
    console.log('PASS archived contract file selection and upload at 1280px and 390px');
  } finally {
    await browser.close();
  }
}
main().catch(error => {console.error(error); process.exitCode = 1;});

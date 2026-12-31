async function createProduct(page, base, { category, code, name }) {
    await page.goto(base + '/products/categories');
    await page.getByRole('button', { name: '新建分类', exact: true }).click();
    await page.getByLabel('分类名称').fill(category);
    await page.getByRole('button', { name: '保存分类', exact: true }).click();
    await page.getByRole('cell', { name: category, exact: true }).waitFor();

    await page.goto(base + '/products/new');
    await page.getByLabel('产品编码（选填）').fill(code);
    await page.getByLabel('名称', { exact: true }).fill(name);
    await page.getByLabel(/^分类/).selectOption({ label: category });
    await page.getByRole('button', { name: '保存', exact: true }).click();
    await page.waitForURL(/\/products\/[0-9a-f-]{36}$/);
    return page.url();
}

module.exports = { createProduct };

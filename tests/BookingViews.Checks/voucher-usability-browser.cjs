const {chromium} = require('playwright');
const fs = require('node:fs');
const assert = require('node:assert/strict');
(async () => {
    const browser = await chromium.launch({channel:'chrome', headless:true});
    try {
        const page = await browser.newPage({viewport:{width:390,height:844}});
        await page.route('https://voucher.test/**', r => r.fulfill({contentType:'image/jpeg', body:Buffer.from([255,216,255,217])}));
        await page.setContent('<form><input id="Phone"></form><a href="https://voucher.test/Esporta?format=jpg">Scarica JPG</a><button data-share-url="https://voucher.test/Esporta?format=jpg" data-share-name="FMP-test.jpg">Condividi</button><p id="share-status"></p>');
        await page.evaluate(() => {
            Object.defineProperty(navigator,'canShare',{value:() => true, configurable:true});
            Object.defineProperty(navigator,'share',{value:async data => { window.shared = data.files[0].name; }, configurable:true});
        });
        await page.addScriptTag({content:fs.readFileSync('FullMetalPaintballCarmagnola/wwwroot/js/vouchers.js','utf8')});
        await page.locator('#Phone').fill('0039 (346) 123-4567');
        await page.locator('#Phone').blur();
        assert.equal(await page.locator('#Phone').inputValue(), '+393461234567');
        const before = page.url();
        await page.getByText('Scarica JPG',{exact:true}).click();
        await page.waitForFunction(() => [...document.querySelectorAll('dialog[open] button')].some(b => b.textContent === 'Salva / condividi' && !b.disabled));
        await page.getByRole('button',{name:'Salva / condividi',exact:true}).click();
        assert.equal(await page.evaluate(() => window.shared), 'FMP-test.jpg');
        assert.equal(page.url(), before);
        await page.getByRole('button',{name:'Chiudi',exact:true}).click();
        assert.equal(await page.locator('dialog[open]').count(),0);
        await page.evaluate(() => Object.defineProperty(navigator,'share',{value:async () => { throw new DOMException('Cancelled','AbortError'); },configurable:true}));
        await page.getByText('Scarica JPG',{exact:true}).click();
        await page.waitForFunction(() => !document.querySelector('dialog[open] button').disabled);
        await page.getByRole('button',{name:'Salva / condividi',exact:true}).click();
        assert((await page.locator('dialog[open] p').innerText()).includes('annullata'));
        assert.equal(page.url(), before);
        await page.getByRole('button',{name:'Chiudi',exact:true}).click();
        console.log('PASS: phone formatting, file sharing, close and unchanged management page');
    } finally { await browser.close(); }
})();

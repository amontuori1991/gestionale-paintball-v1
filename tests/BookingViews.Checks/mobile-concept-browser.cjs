const {chromium}=require('playwright');
const path=require('node:path');
const assert=require('node:assert/strict');
(async()=>{
 const browser=await chromium.launch({channel:'chrome',headless:true});
 try{
 for(const width of [390,1440,320]){
  const page=await browser.newPage({viewport:{width,height:900}});
  const errors=[];page.on('pageerror',e=>errors.push(e.message));
  await page.goto('file:///'+path.resolve('FullMetalPaintballCarmagnola/wwwroot/preview/mobile-concept.html').replaceAll('\\','/'));
  await page.waitForTimeout(500);
  if(width===390)await page.screenshot({path:'.codex-build/mobile-concept-phone.png',fullPage:true});
  if(width===1440)await page.screenshot({path:'.codex-build/mobile-concept-desktop.png',fullPage:true});
  await page.locator('[data-page="bookings"]').first().click();
  await page.locator('[data-filter="unpaid"]').click();
  assert.equal(await page.locator('.booking').count(),1);
  await page.locator('.booking').click();
  await page.locator('[data-action="payment"]').click();
  await page.locator('[data-action="paid"]').click();
  assert.equal(await page.locator('[data-action="payment"]').count(),0);
  await page.locator('[data-action="staff"]').click();
  await page.getByLabel('Simone',{exact:true}).check();
  await page.getByRole('button',{name:'Salva nella demo'}).click();
  await page.selectOption('#role','staff');
  await page.locator('[data-page="today"]').click();
  assert.equal(await page.locator('[data-action="new"]').count(),0);
  await page.selectOption('#role','admin');
  assert(await page.evaluate(()=>document.documentElement.scrollWidth<=innerWidth));
  assert.deepEqual(errors,[]);
  await page.close();
 }
 console.log('PASS: 320/390/1440 layouts, navigation, filters, payment demo, staff selection and role switch');
 }finally{await browser.close();}
})();

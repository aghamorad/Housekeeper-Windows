const { chromium } = require(process.env.PLAYWRIGHT_MODULE || 'playwright');
const fs=require('fs'); const assert=require('assert/strict');
const html=fs.readFileSync(process.argv[2], 'utf8');
const out=process.argv[3]; fs.mkdirSync(out,{recursive:true});
(async()=>{
const browser=await chromium.launch({...(process.env.CHROMIUM_EXECUTABLE ? {executablePath:process.env.CHROMIUM_EXECUTABLE} : {}),headless:true,args:['--disable-background-networking','--no-default-browser-check','--disable-sync']});
let pass=0,fail=0;
try {
  const page=await browser.newPage({viewport:{width:980,height:700}});
  let errors=[], calls=[]; let speedFail=false, warpFail=false, scanFail=false, infoFail=false;
  page.on('pageerror', e=>errors.push(String(e)));
  await page.addInitScript(()=>localStorage.setItem('hk.tourDone.v1','1'));
  await page.route('**/*',async r=>{
    const u=new URL(r.request().url()); const p=u.pathname;
    if(u.host!=='127.0.0.1:48999') return r.abort();
    if(p==='/') return r.fulfill({contentType:'text/html',body:html});
    if(p==='/favicon.ico') return r.fulfill({status:204});
    calls.push(p);
    let response, status=200;
    if(p==='/api/info') { response={machine:'QA-PC',os:'Windows fixture',arch:'X64',version:'0.2.2',home:'C:\\Users\\Fixture',quarantine:'C:\\Users\\Fixture\\Quarantine',warpEndpoints:['192.0.2.1:443'],dnsPresets:[]}; if(infoFail){status=503;response={error:'Unavailable'};}}
    else if(p==='/api/update') response={updateAvailable:false,currentVersion:'0.2.2',message:'No update in fixture'};
    else if(p==='/api/ui-ready') response={ok:true};
    else if(p==='/api/review') response={summary:'Synthetic review: no personal files'};
    else if(p==='/api/space') {
      const t=u.searchParams.get('path');
      if(t.endsWith('Slow')) {await new Promise(r=>setTimeout(r,450)); response=[{name:'OLD_RESULT',sizeBytes:999,isDirectory:false}]}
      else if(t.endsWith('Fast')) response=[{name:'NEW_RESULT',sizeBytes:123,isDirectory:false}];
      else if(t.endsWith('Fail')) {status=503; response={error:'Unavailable'};}
      else response=['Slow','Fast','Fail'].map(n=>({name:n,path:t+'\\'+n,isDirectory:true,sizeBytes:100}));
      if(Array.isArray(response)) response={ok:true,path:t,parentPath:t==='C:\\Users\\Fixture'?null:'C:\\Users\\Fixture',entries:response,message:'Fixture scan',limited:false};
    } else if(p==='/api/speed') { response={verdict:'Fixture speed',downloadMbps:10,uploadMbps:2,pingMs:40,jitterMs:6}; if(speedFail){status=503;response={error:'Offline'}} }
    else if(p==='/api/warp'){response={message:'Fixture result',confText:'SYNTHETIC CONFIG ONLY'}; if(warpFail){status=503;response={error:'Offline'}}}
    else if(p==='/api/cf/scan'){response=[{ip:'192.0.2.8',latencyMs:20,quality:'Fixture'}];if(scanFail){status=503;response={error:'Offline'}}}
    else if(p==='/api/cf/verify') response={accountName:'Fixture',subdomain:'test',workers:[]};
    else response={ok:true};
    return r.fulfill({status,contentType:'application/json',body:JSON.stringify(response)});
  });
  const test=async(name, fn)=>{try{await fn();pass++; console.log('PASS '+name)}catch(e){fail++; console.log('FAIL '+name+' '+e.message)}};
  await page.goto('http://127.0.0.1:48999/#token=synthetic-fixture&tab=home');
  await page.waitForTimeout(300);
  await test('initial meaningful view',async()=>{assert.match(await page.locator('#sysLine').textContent(),/QA-PC/); await page.screenshot({path:out+'/home.png'});});
  await test('space fast result wins over slow prior selection',async()=>{
    await page.locator('[data-tab=space]').click();await page.getByText('Scan Home Folder',{exact:true}).click();
    await page.getByText('Folder: Slow',{exact:true}).click(); await page.getByText('Folder: Fast',{exact:true}).click();
    await page.waitForTimeout(650);
    assert.match(await page.locator('#spaceList').textContent(),/NEW_RESULT/);
    assert.doesNotMatch(await page.locator('#spaceList').textContent(),/OLD_RESULT/);
  });
  await test('space failed response clears stale results and shows readable failure',async()=>{
    await page.evaluate(()=>loadSpace('C:\\Users\\Fixture\\Fail')).catch(()=>{});
    await page.waitForTimeout(80);
    const text=await page.locator('#spaceList').textContent();assert.match(text,/fail|could not|unavailable/i);assert.doesNotMatch(text,/OLD_RESULT|NEW_RESULT/);
  });
  await test('home Up never traverses outside home',async()=>{
    const initial=calls.length; await page.evaluate(()=>{currentSpacePath=homePath;spaceGoUp()}); await page.waitForTimeout(100);
    assert.equal(calls.length,initial);
  });
  await test('speed failed run is terminal and does not fabricate values',async()=>{
    speedFail=true; await page.locator('[data-tab=speed]').click(); await page.locator('button[onclick="runSpeed()"]').click(); await page.waitForTimeout(100);
    const t=await page.locator('#speedOut').textContent(); assert.match(t,/failed|could not|unavailable|offline/i);assert.doesNotMatch(t,/undefined/);
  });
  await test('failed WARP regeneration clears previous output',async()=>{
    await page.locator('[data-tab=vpn]').click();await page.locator('button[onclick="genWarp()"]').click();await page.waitForTimeout(100);
    assert.equal(await page.locator('#warpOut').textContent(),'SYNTHETIC CONFIG ONLY');
    warpFail=true;await page.locator('button[onclick="genWarp()"]').click();await page.waitForTimeout(100);
    assert.equal(await page.locator('#warpOut').textContent(),'');assert.equal(await page.locator('#warpActions').isVisible(),false);
    assert.match(await page.locator('#warpStatus').textContent(),/fail|offline|could not/i);
  });
  await test('failed CF scan clears results and explains failure',async()=>{
    await page.locator('button[onclick="scanIps()"]').click();await page.waitForTimeout(100);assert.match(await page.locator('#ipList').textContent(),/192\.0\.2\.8/);
    scanFail=true;await page.locator('button[onclick="scanIps()"]').click();await page.waitForTimeout(100);
    assert.equal(await page.locator('#ipList').textContent(),'');assert.match(await page.locator('#cfStatus').textContent(),/fail|offline|could not/i);
  });
  await test('narrow enlarged text: all guide controls reachable',async()=>{
    await page.setViewportSize({width:540,height:450}); await page.evaluate(()=>applyZoom(1.4));await page.evaluate(()=>startTour(0));
    for(let i=0;i<4;i++){const r=await page.locator('#tourNextBtn').boundingBox();assert.ok(r && r.x>=0 && r.y>=0&&r.x+r.width<=541&&r.y+r.height<=451,JSON.stringify(r));await page.screenshot({path:out+'/tour-'+i+'.png'});await page.locator('#tourNextBtn').click();}
    assert.equal(await page.locator('#tourLayer').isVisible(),false);
  });
  await test('no uncaught exceptions',async()=>assert.deepEqual(errors,[]));
  await test('failed startup gives usable error instead of blank or stale version',async()=>{
    infoFail=true;await page.reload();await page.waitForTimeout(300);
    assert.match(await page.locator('#sysLine').textContent(),/could not|unavailable|offline|failed/i);
  });
} finally { await browser.close() }
console.log(`Result: ${pass} passed, ${fail} failed`);process.exitCode=fail?1:0;
})().catch(e=>{console.error(e);process.exitCode=2});

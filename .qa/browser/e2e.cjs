const { chromium, expect } = require('@playwright/test');
const fs=require('node:fs'), path=require('node:path'), assert=require('node:assert/strict');
const out=process.env.QA_EVIDENCE, base='http://localhost:4200', apiBase='https://localhost:7080/api';
const pwd=process.env.QA_PASSWORD;
const results=[];
const opts={ignoreHTTPSErrors:true, timezoneId:'Asia/Ho_Chi_Minh', viewport:{width:1440,height:900}};
const pause=ms=>new Promise(r=>setTimeout(r,ms));
let browser;
async function waitText(page,text){await expect(page.getByText(text,{exact:true}).first()).toBeVisible({timeout:20000});}
const button=(p,n)=>p.getByRole('button',{name:n,exact:true});
async function screenshot(p,name){await p.screenshot({path:path.join(out,name+'.png'),fullPage:true});}
async function scenario(name,p,fn) {
  const started=Date.now(); console.log('BEGIN '+name);
  try{await fn(); await screenshot(p,name); results.push({name,result:'PASS',ms:Date.now()-started});console.log('PASS '+name)}
  catch(e){results.push({name,result:'FAIL',message:String(e),ms:Date.now()-started});await screenshot(p,name+'-FAIL').catch(()=>{});console.error('FAIL '+name+' '+e.message);console.error('FAILED PAGE: '+p.url());throw e}
  finally{fs.writeFileSync(path.join(out,'browser-results.json'),JSON.stringify(results,null,2));}
}
async function login(p,user) {
  await p.goto(base+'/login');
  await p.locator('#username').fill(user); await p.locator('#password').fill(pwd);
  const res=p.waitForResponse(r=>r.url().endsWith('/api/auth/login')&&r.request().method()==='POST');
  await button(p,'Đăng nhập').click(); assert.equal((await res).status(),200);
  await p.waitForFunction(u=>JSON.parse(localStorage.getItem('auth_user')||'{}').username===u ||
    JSON.parse(localStorage.getItem('auth_user')||'{}').userId===u,user);
  await p.waitForURL(base+'/',{timeout:20000});
}
async function go(p,route){await p.goto(base+route,{waitUntil:'domcontentloaded'});}
async function request(p,method,route,body,expected=200) {
  // Keep evidence on the same real browser transport as the UI. A separate
  // Node APIRequestContext repeatedly reset its LocalDB/Kestrel QA connection.
  const response=await p.evaluate(async ({url,method,body})=>{
    const token=localStorage.getItem('access_token');
    const headers={...(token?{Authorization:'Bearer '+token}:{}),...(body===undefined?{}:{'Content-Type':'application/json'})};
    const res=await fetch(url,{method,headers,...(body===undefined?{}:{body:JSON.stringify(body)})});
    return {status:res.status,raw:await res.text()};
  },{url:apiBase+route,method,body});
  assert.equal(response.status,expected,method+' '+route+' expected '+expected+' actual '+response.status+' body '+response.raw.slice(0,1200));
  return response.raw?JSON.parse(response.raw):null;
}
async function mutation(p,method,route,click,expected=200) {
  const promise=p.waitForResponse(r=>r.url().endsWith('/api'+route)&&r.request().method()===method,{timeout:20000});
  await click(); const r=await promise;
  assert.equal(r.status(),expected,route+' actual '+r.status()+' '+(await r.text()).slice(0,1200));
  return r.json();
}
async function schedule(p,days,location) {
  const panel=p.locator('app-interview-actions');
  await panel.locator('input[type=datetime-local]').fill(new Date(Date.now()+days*86400000+7*3600000).toISOString().slice(0,16));
  await panel.locator('select').selectOption('OFFLINE');
  await panel.locator('input[type=text]').fill(location);
}
async function confirm(p,id,sv) {
  await button(p,'Xác nhận tham gia').click();
  const data=await mutation(p,'PATCH','/candidate/interviews/'+id+'/confirm',()=>button(p,'Đồng ý xác nhận').click());
  assert.equal(data.confirmationStatus,'CONFIRMED');assert.equal(data.scheduleVersion,sv);
  await waitText(p,'Đã xác nhận');return data;
}
async function delivered(p,count) {
  for(let i=0;i<25;i++){
    const res=await request(p,'GET','/notifications?page=1&pageSize=100');
    if(res.totalCount===count)return res.items;
    await pause(1000);
  }
  throw Error('Notification count did not reach '+count);
}
(async()=>{
  browser=await chromium.launch({headless:true});
  const adminC=await browser.newContext(opts), recC=await browser.newContext(opts), candC=await browser.newContext(opts), otherC=await browser.newContext(opts), recOtherC=await browser.newContext(opts);
  const admin=await adminC.newPage(), rec=await recC.newPage(), cand=await candC.newPage(), other=await otherC.newPage(), recOther=await recOtherC.newPage();
  for(const p of [admin,rec,cand,other,recOther]){p.setDefaultTimeout(20000);p.on('pageerror',e=>console.log('PAGE ERROR: '+e.message));}

  let id, initial, changed, confirmed;
  try{
    await scenario('01-admin-dashboard-session-switch',admin,async()=>{
      await login(admin,'qa-admin');
      const firstResponse=admin.waitForResponse(r=>r.request().method()==='GET' && new URL(r.url()).pathname==='/api/admin/dashboard/statistics',{timeout:30000});
      await go(admin,'/dashboard');await waitText(admin,'Tổng quan hệ thống');
      const response=await firstResponse;assert.equal(response.status(),200);
      const data=await response.json();
      for(const [key,val] of Object.entries({totalUsers:7,totalCandidates:3,totalRecruiters:2,totalCompanies:2,totalJobs:5,totalApplications:5})){
        assert.equal(data[key],val,key+' API'); await expect(admin.locator('[data-statistic="'+key+'"]')).toHaveText(String(val));
      }
      await expect(admin.locator('.account-name')).toHaveText('qa-admin');
      await expect(admin.locator('.workspace-sidebar .sidebar-identity strong')).toHaveText('qa-admin');
      await admin.evaluate(()=>window.__qaSameDocument=true);
      let refreshes=0;
      const initialToken=await admin.evaluate(()=>localStorage.getItem('access_token'));
      await admin.evaluate(()=>{
        const initialToken=localStorage.getItem('access_token');
        window.__qaStorageEvents=[];
        window.addEventListener('storage',ev=>{
          if(ev.key==='auth_user'||ev.key==='access_token'){
            window.__qaStorageEvents.push({key:ev.key,user:JSON.parse(localStorage.getItem('auth_user')||'{}').userId,
              tokenChanged:localStorage.getItem('access_token')!==initialToken});
          }
        },true);
      });
      const onRequest=r=>{if(r.method()==='GET' && new URL(r.url()).pathname==='/api/admin/dashboard/statistics'){
        refreshes++;console.log('DASHBOARD REFRESH '+refreshes+' '+(r.headers().authorization==='Bearer '+initialToken?'original credential':'replacement credential'));
      }};
      admin.on('request',onRequest);
      const second=await adminC.newPage();await login(second,'qa-admin-b');
      await expect(admin.locator('.greeting')).toContainText('qa-admin-b');
      await expect(admin.locator('.account-name')).toHaveText('qa-admin-b');
      await expect(admin.locator('.workspace-sidebar .sidebar-identity strong')).toHaveText('qa-admin-b');
      await expect(admin.locator('.workspace-sidebar .sidebar-identity small')).toHaveText('Quản trị viên');
      await expect(admin.locator('[data-statistic="totalJobs"]')).toHaveText('5');
      assert.equal(new URL(admin.url()).pathname,'/dashboard');
      assert.equal(await admin.evaluate(()=>window.__qaSameDocument),true,'must synchronize without reloading or navigating');
      console.log('AUTH STORAGE EVENTS '+JSON.stringify(await admin.evaluate(()=>window.__qaStorageEvents)));
      await expect.poll(()=>refreshes).toBe(1);await pause(700);assert.equal(refreshes,1,'one refresh for login storage event pair');
      admin.off('request',onRequest);await second.close();
    });
    await scenario('02-manage-companies-update',admin,async()=>{
      await go(admin,'/admin/companies');await button(admin,'QA Technology').waitFor();
      await admin.locator('#company-search').fill('not-a-company');await button(admin,'Tìm kiếm').click();await waitText(admin,'Không tìm thấy doanh nghiệp');
      await admin.locator('#company-search').fill('QA Technology');await button(admin,'Tìm kiếm').click();await button(admin,'QA Technology').click();
      await button(admin,'Chỉnh sửa').click();await admin.locator('#company-name').fill('Cancelled');await button(admin,'Hủy').click();
      assert.equal((await request(admin,'GET','/admin/companies/qa-co-1')).name,'QA Technology');
      await button(admin,'Chỉnh sửa').click();
      await admin.locator('#company-name').fill('QA Technology Updated');
      await admin.locator('#company-website').fill('https://example.test/updated');
      await button(admin,'Lưu thay đổi').click();
      await mutation(admin,'PUT','/admin/companies/qa-co-1',()=>button(admin,'Xác nhận lưu').click());
      await admin.reload();await button(admin,'QA Technology Updated').waitFor();
      let c=await request(admin,'GET','/admin/companies/qa-co-1');assert.equal(c.name,'QA Technology Updated');
    });
    await scenario('03-admin-close-job',admin,async()=>{
      await go(admin,'/admin/jobs/qa-job-close');await waitText(admin,'QA Admin Close Job');
      await button(admin,'Đóng tin tuyển dụng').click();
      await mutation(admin,'PATCH','/admin/jobs/qa-job-close/close',()=>button(admin,'Xác nhận đóng').click());
      await waitText(admin,'Đóng tin tuyển dụng thành công.');assert.equal((await request(admin,'GET','/admin/jobs/qa-job-close')).status,'CLOSED');
    });
    await scenario('04-recruiter-create-interview',rec,async()=>{
      await login(rec,'qa-owner');await go(rec,'/recruiter/jobs/qa-job-create/applications/qa-app-create');
      await button(rec,'Đặt lịch phỏng vấn').click();
      await button(rec,'Lưu').click();await expect(rec.locator('app-interview-actions [role=alert]')).toBeVisible();
      await schedule(rec,1,'QA Browser Room 1');
      initial=await mutation(rec,'POST','/recruiter/jobs/qa-job-create/applications/qa-app-create/interview',()=>button(rec,'Lưu').click(),201);
      id=initial.interviewId;assert.equal(initial.scheduleVersion,1);assert.equal(initial.confirmationStatus,'PENDING');
      await rec.waitForURL(base+'/recruiter/interviews/'+id);await waitText(rec,'QA Browser Room 1');
      const application=await request(rec,'GET','/recruiter/jobs/qa-job-create/applications/qa-app-create');
      assert.equal(application.status,'INTERVIEW');assert.equal(application.interviewId,id);
      await go(rec,'/recruiter/jobs/qa-job-create/applications/qa-app-create');
      await rec.getByRole('link',{name:'Xem lịch phỏng vấn',exact:true}).click();await waitText(rec,'QA Browser Room 1');
    });
    await scenario('05-candidate-confirm-invitation',cand,async()=>{
      await login(cand,'qa-candidate');await go(cand,'/candidate/interviews');
      const row=cand.locator('.interview-card').filter({hasText:'QA Schedule Interview'});await row.getByRole('link',{name:'Xem chi tiết'}).click();
      await button(cand,'Xác nhận tham gia').click();await button(cand,'Hủy').click();await waitText(cand,'Chờ xác nhận');
      confirmed=await confirm(cand,id,1);
      await cand.reload();await waitText(cand,'Đã xác nhận');
    });
    await scenario('06-recruiter-view-reschedule',rec,async()=>{
      await go(rec,'/recruiter/interviews');
      const row=rec.locator('.interview-card').filter({hasText:'QA Schedule Interview'});await expect(row).toContainText('Đã xác nhận');
      await row.getByRole('link',{name:'Xem chi tiết'}).click();
      await button(rec,'Đổi lịch phỏng vấn').click();await schedule(rec,2,'QA Browser Room 2');
      changed=await mutation(rec,'PATCH','/recruiter/interviews/'+id+'/schedule',()=>button(rec,'Lưu').click());
      assert.equal(changed.scheduleVersion,2);assert.equal(changed.confirmationStatus,'PENDING');assert.equal(changed.confirmedAtUtc,null);
      await waitText(rec,'QA Browser Room 2');await waitText(rec,'Chưa xác nhận');
    });
    await scenario('07-stale-confirm-and-new-version',cand,async()=>{
      const stale=await request(cand,'PATCH','/candidate/interviews/'+id+'/confirm',{expectedScheduleVersion:1},409);assert.equal(stale.code,'STALE_VERSION');
      await go(cand,'/candidate/interviews/'+id);await waitText(cand,'QA Browser Room 2');confirmed=await confirm(cand,id,2);
      await go(rec,'/recruiter/interviews/'+id);await waitText(rec,'Đã xác nhận');
    });
    await scenario('08-AC3-confirm-retry-cutoff',cand,async()=>{
      const before=await request(cand,'GET','/candidate/interviews/'+id);
      const repeated=await request(cand,'PATCH','/candidate/interviews/'+id+'/confirm',{expectedScheduleVersion:2});
      assert.equal(repeated.confirmedAtUtc,before.confirmedAtUtc);assert.equal(repeated.scheduleVersion,2);
      const old=await request(cand,'GET','/candidate/interviews/qa-interview-expired');
      assert.equal(old.confirmationStatus,'CONFIRMED');
      const late=await request(cand,'PATCH','/candidate/interviews/qa-interview-expired/confirm',{expectedScheduleVersion:1},409);
      assert.equal(late.code,'INTERVIEW_ALREADY_STARTED');
      const after=await request(cand,'GET','/candidate/interviews/qa-interview-expired');
      assert.equal(after.confirmedAtUtc,old.confirmedAtUtc);assert.equal(after.scheduleVersion,old.scheduleVersion);
      await go(cand,'/candidate/interviews/qa-interview-expired');await waitText(cand,'Đã xác nhận');
      await expect(button(cand,'Xác nhận tham gia')).toHaveCount(0);
    });
    await scenario('09-record-result-and-accept',rec,async()=>{
      await go(rec,'/recruiter/jobs/qa-job-result/applications/qa-app-result');
      await rec.getByRole('link',{name:'Xem lịch phỏng vấn',exact:true}).waitFor();
      await expect(rec.locator('[data-transition=ACCEPTED]')).toHaveCount(0);
      await rec.getByRole('link',{name:'Xem lịch phỏng vấn',exact:true}).click();
      await button(rec,'Ghi nhận kết quả').click();await rec.locator('app-interview-actions textarea').fill('QA browser accepted result');
      const result=await mutation(rec,'PATCH','/recruiter/interviews/qa-interview-result/result',()=>button(rec,'Lưu').click());
      assert.equal(result.hasResult,true);await waitText(rec,'QA browser accepted result');
      await rec.getByRole('link',{name:'Xem hồ sơ ứng viên'}).click();
      await rec.locator('[data-transition=ACCEPTED]').click();
      await mutation(rec,'PATCH','/recruiter/jobs/qa-job-result/applications/qa-app-result/status',()=>button(rec,'Xác nhận').click());
      assert.equal((await request(rec,'GET','/recruiter/jobs/qa-job-result/applications/qa-app-result')).status,'ACCEPTED');
    });
    await scenario('10-notification-worker-and-recipients',cand,async()=>{
      const items=await delivered(cand,4);
      const update=items.find(x=>x.type==='INTERVIEW_RESCHEDULED');assert.ok(update);
      assert.equal(items.filter(x=>x.type==='INTERVIEW_SCHEDULED').length,1);
      assert.equal(items.filter(x=>x.type==='INTERVIEW_RESCHEDULED').length,1);
      await go(cand,'/notifications');await waitText(cand,'Cập nhật lịch phỏng vấn');
      await cand.getByRole('link',{name:'Xem chi tiết: Cập nhật lịch phỏng vấn'}).click();await expect(cand.locator('.detail-card')).toContainText('QA Browser Room 2');
      await login(other,'qa-candidate-other');assert.equal((await request(other,'GET','/notifications')).totalCount,0);
      await request(other,'GET','/notifications/'+update.notificationId,undefined,404);
    });
    await scenario('11-ownership-and-role-boundaries',other,async()=>{
      await request(other,'GET','/candidate/interviews/'+id,undefined,404);
      await request(other,'PATCH','/candidate/interviews/'+id+'/confirm',{expectedScheduleVersion:2},404);
      await request(other,'GET','/admin/companies',undefined,403);
      await go(other,'/admin/companies');await expect(other).not.toHaveURL(base+'/admin/companies');
      await login(recOther,'qa-other');await request(recOther,'GET','/recruiter/interviews/'+id,undefined,404);
      await go(recOther,'/recruiter/interviews/'+id);await expect(recOther.getByText('Không tìm thấy lịch phỏng vấn.',{exact:true})).toBeVisible();
      await go(other,'/candidate/interviews/'+id);await waitText(other,'Không tìm thấy lịch phỏng vấn.');
    });
    await scenario('12-admin-lock-unlock-and-role-change',admin,async()=>{
      await go(admin,'/admin/users');await admin.getByRole('button',{name:'Xem chi tiết qa-candidate-other'}).click();
      await button(admin,'Khóa tài khoản').click();
      let locker=await mutation(admin,'PATCH','/admin/users/qa-candidate-other/status',()=>button(admin,'Xác nhận').click());
      assert.equal(locker.accountStatus,'LOCKED');await request(other,'GET','/candidate/interviews',undefined,401);
      await button(admin,'Mở khóa tài khoản').click();
      locker=await mutation(admin,'PATCH','/admin/users/qa-candidate-other/status',()=>button(admin,'Xác nhận').click());assert.equal(locker.accountStatus,'ACTIVE');
      await request(other,'GET','/candidate/interviews',undefined,401);
      await go(admin,'/admin/users');await admin.getByRole('button',{name:'Xem chi tiết qa-role'}).click();await button(admin,'Đổi vai trò').click();
      const editor=admin.locator('section.editor[aria-label="Đổi vai trò"]');
      await editor.locator('select').first().selectOption('RECRUITER');
      await expect(editor.locator('select').first()).toHaveValue('RECRUITER');
      const company=editor.locator('select').nth(1);await expect(company).toBeVisible({timeout:20000});
      await expect(company.locator('option[value="qa-co-2"]')).toHaveCount(1,{timeout:20000});
      await company.selectOption('qa-co-2');await expect(company).toHaveValue('qa-co-2');
      const role=await mutation(admin,'PATCH','/admin/users/qa-role/role',()=>button(admin,'Xác nhận đổi vai trò').click());assert.equal(role.role,'RECRUITER');assert.equal(role.companyId,'qa-co-2');
    });
    await scenario('13-cross-tab-logout-and-role-switch',admin,async()=>{
      await go(admin,'/dashboard');await waitText(admin,'Tổng quan hệ thống');
      const second=await adminC.newPage();await go(second,'/dashboard');await waitText(second,'Tổng quan hệ thống');
      await button(second,'Tài khoản').click();await button(second,'Đăng xuất').click();
      await admin.waitForURL(base+'/login',{timeout:20000});
      assert.equal(await admin.evaluate(()=>localStorage.getItem('access_token')),null);
      assert.equal(await admin.evaluate(()=>localStorage.getItem('auth_user')),null);
      await expect(admin.locator('.account-name')).toHaveCount(0);

      await login(admin,'qa-admin-b');await go(admin,'/dashboard');await waitText(admin,'Tổng quan hệ thống');
      await expect(admin.locator('.account-name')).toHaveText('qa-admin-b');
      await login(second,'qa-candidate');
      await expect(admin.locator('.account-name')).toHaveText('qa-candidate');
      await expect(admin.locator('.workspace-sidebar .sidebar-identity strong')).toHaveText('qa-candidate');
      await expect(admin.locator('.workspace-sidebar .sidebar-identity small')).toHaveText('Ứng viên');
      await expect(admin.locator('.workspace-sidebar').getByRole('link',{name:'Quản lý tài khoản',exact:true})).toHaveCount(0);
      await expect(admin.locator('.workspace-sidebar').getByRole('link',{name:'Hồ sơ cá nhân',exact:true})).toBeVisible();
      await expect(admin.locator('app-admin-dashboard')).toHaveCount(0);
      await expect(admin.locator('.greeting')).toContainText('qa-candidate');await second.close();
    });
    assert.equal(results.length,13);console.log('BROWSER E2E PASS: 13/13');
  } finally {

    await browser.close();
  }
})().catch(e=>{console.error(e.stack);process.exitCode=1;});

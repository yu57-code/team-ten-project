import {spawn} from "node:child_process";
import {mkdtemp,rm,writeFile} from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import assert from "node:assert/strict";
const mockMode=process.argv.includes("phase52-mock");
const base=mockMode?"https://localhost:17451":"https://localhost:7018", profiles=[];
const chrome=process.env.PHASE77_CHROMIUM;
const delay=ms=>new Promise(r=>setTimeout(r,ms));
class WaitTimeout extends Error {}
class ProbeLost extends Error {}
function detachReason(value) {
 const known = new Map([
   ["target_closed", "target_closed"], ["Target closed.", "target_closed"],
   ["Render process gone.", "renderer_gone"],
   ["replaced_with_devtools", "replaced_with_devtools"],
   ["Connection closed.", "connection_closed"]
 ]);
 return known.get(value) ?? "unclassified";
}
let activeCase="Chromium startup", activeStep="open browser", activePage, expectation="browser debugger reachable";
function step(test, page, action, expected) {
 activeCase=test; activePage=page; activeStep=action; expectation=expected;
}
async function wait(fn,label,ms=15000){
 const at=Date.now()+ms; let probeError;
 while(Date.now()<at){try{if(await fn())return;}catch(e){if(e instanceof ProbeLost)throw e;probeError=e?.constructor?.name;}await delay(120);}
 throw new WaitTimeout(label,{cause:probeError});
}
let loginRequests=0, frames=0, pollMessages=0, leaks=0;
const sensitive=new Set();
async function profile(port,fallback=false){
 const dir=await mkdtemp(path.join(os.tmpdir(),"ImagingAI451-Chromium-"));
 const proc=spawn(chrome,["--user-data-dir="+dir,"--remote-debugging-port="+port,"--no-proxy-server","--disable-background-networking","about:blank"],{windowsHide:true,stdio:"ignore"});
 const instance={dir,proc,stopping:false};
 profiles.push(instance);const root="http://127.0.0.1:"+port;
 await wait(async()=> (await fetch(root+"/json/version")).ok,"Chromium startup");
 const info=await fetch(root+"/json/version").then(r=>r.json());
 const observer=new WebSocket(info.webSocketDebuggerUrl);
 instance.observer=observer;
 const targets=new Map();
 await new Promise((resolve,reject)=>{
   const timer=setTimeout(()=>reject(new WaitTimeout("CDP target discovery")),4000);
   observer.addEventListener("open",()=>observer.send(JSON.stringify({id:1,method:"Target.setDiscoverTargets",params:{discover:true}})));
   observer.addEventListener("error",()=>{clearTimeout(timer);reject(new ProbeLost("CDP observer unavailable"));},{once:true});
   observer.addEventListener("message",event=>{
     const message=JSON.parse(event.data);
     if(message.id===1){
       clearTimeout(timer);
       if(message.error)reject(new ProbeLost("CDP target discovery rejected"));else resolve();
       return;
     }
     const details=message.params??{};
     targets.get(details.targetId??details.targetInfo?.targetId)?.(message.method);
   });
 });
 proc.on("exit",()=>{for(const observe of targets.values())observe("browserExit");});
 observer.onclose=()=>{for(const observe of targets.values())observe("observerClose");};
 return async function newPage(){
 const tab=await (await fetch(root+"/json/new?about:blank",{method:"PUT"})).json(),ws=new WebSocket(tab.webSocketDebuggerUrl);
 await new Promise((r,j)=>{ws.onopen=r;ws.onerror=j});
 const mockObserved=new Set();
 let mockInputs=[];
 let incomingFrames=0;
 let id=0, documentSerial=0, socketHandshakes=0, documentBaseline=0, httpSequence=0;
 const responses=new Map(),requests=new Map(), http=[];
 const lifecycle={created:1,changed:0,destroyed:0,crashed:0,detached:null,socketCloseCode:null,
   socketErrors:0,browserExited:false,observerClosed:false,explicitClose:false};
 let lost;
 const lose=(reason)=>{
   if(lifecycle.explicitClose || instance.stopping)return;
   lost??=new ProbeLost(reason);
   for(const request of responses.values())request.reject(lost);
   responses.clear();
 };
 targets.set(tab.id,event=>{
   if(event==="Target.targetInfoChanged")lifecycle.changed++;
   if(event==="Target.targetDestroyed"){lifecycle.destroyed++;lose("CDP target destroyed");}
   if(event==="Target.targetCrashed"){lifecycle.crashed++;lose("CDP target crashed");}
   if(event==="browserExit"){lifecycle.browserExited=true;lose("Chromium process exited");}
   if(event==="observerClose")lifecycle.observerClosed=true;
 });
 ws.onclose=event=>{lifecycle.socketCloseCode=event.code;lose("CDP page socket closed");};
 ws.onerror=()=>{lifecycle.socketErrors++;lose("CDP page socket error");};
 const transport=()=>({...lifecycle,socketState:ws.readyState,documents:documentSerial,probeFailure:lost?.message});
 const apiNames=new Set(["/api/auth/csrf","/api/auth/login","/api/auth/otp/verify","/api/auth/otp/resend","/api/auth/select-role","/api/auth/me","/api/auth/logout"]);
 const safeCodes=new Set(["invalid_csrf","invalid_request","invalid_credentials","invalid_session","invalid_role_selection","role_not_allowed","logout_required","rate_limited","service_unavailable","session_store_unavailable","session_unavailable","account_store_unavailable","pending_store_unavailable"]);
 const record=(p)=>{
   const u=new URL(p.response.url);
   if(u.origin!==base || !apiNames.has(u.pathname))return;
   const retry=Object.entries(p.response.headers).find(([k])=>k.toLowerCase()==="retry-after")?.[1];
   const row={sequence:++httpSequence,request:p.requestId,endpoint:u.pathname,status:p.response.status,retryAfter:retry!==undefined};
   http.push(row);
   if(http.length>40)http.shift();
 };

 const scan=(x)=>{const v=JSON.stringify(x)??"";for(const secret of sensitive)if(v.includes(secret)){leaks++;break}};
 const cmd=(method,params={})=>new Promise((resolve,reject)=>{if(lost){reject(lost);return;}if(ws.readyState!==WebSocket.OPEN){reject(new ProbeLost("CDP page socket unavailable"));return;}const key=++id;const timer=setTimeout(()=>{responses.delete(key);reject(new WaitTimeout("Chromium diagnostic command"));},4000);
 responses.set(key,{resolve:r=>{clearTimeout(timer);resolve(r);},reject:e=>{clearTimeout(timer);reject(e);}});
 try{ws.send(JSON.stringify({id:key,method,params}));}catch(e){responses.get(key)?.reject(e);responses.delete(key);}});
 ws.onmessage=e=>{const m=JSON.parse(e.data),p=m.params;if(m.id){const request=responses.get(m.id);responses.delete(m.id);m.error?request?.reject(Error("browser command failed")):request?.resolve(m.result);return;}
 if(m.method==="Inspector.detached"){lifecycle.detached=detachReason(p?.reason);lose("CDP inspector detached");}
 if(m.method==="Network.webSocketFrameReceived"||m.method==="Network.webSocketFrameSent"){
    frames++;
    const data=p.response.opcode===2?Buffer.from(p.response.payloadData,"base64").toString():p.response.payloadData;
    scan(data);
    if(m.method==="Network.webSocketFrameReceived")incomingFrames++;
    else for(const value of mockInputs)if(data.includes(value))mockObserved.add(value);
 }
 if(m.method==="Runtime.consoleAPICalled"||m.method==="Runtime.exceptionThrown")scan(p);
 if(m.method==="Network.requestWillBeSent"){const u=p.request.url;scan(u);if(u===base+"/api/auth/login"||u===base+"/api/auth/otp/verify"){loginRequests++;}else{scan(p.request.postData);for(const each of p.request.postDataEntries??[])if(each.bytes)scan(Buffer.from(each.bytes,"base64").toString());}if(u.startsWith(base))requests.set(p.requestId,u);}
 if(m.method==="Page.frameNavigated"&&!p.frame.parentId)documentSerial++;
 if(m.method==="Network.webSocketHandshakeResponseReceived"&&[101,200].includes(p.response.status))socketHandshakes++;
 if(m.method==="Network.responseReceived"){
    record(p);
    if(fallback&&p.response.url.startsWith(base+"/_blazor?id="))pollMessages++;
 }
 if(m.method==="Network.responseReceivedExtraInfo"){
    const cookie=Object.entries(p.headers).find(([k])=>k.toLowerCase()==="set-cookie")?.[1];
    if(typeof cookie==="string")for(const line of cookie.split("\n")){
      const match=line.match(/^__Host-ImagingAI\.(?:DevAuth|DevRole|DevCsrf|DevOtp)=([^;]+)/);
      if(match?.[1])sensitive.add(match[1]);
    }
 }
 if(m.method==="Network.loadingFinished"&&requests.has(p.requestId)){const u=requests.get(p.requestId);requests.delete(p.requestId);
 if(u.includes("/reviewer")||u.includes("/admin")||u.includes("/login")||u.includes("/_blazor")||u.includes("/api/auth/"))cmd("Network.getResponseBody",{requestId:p.requestId}).then(r=>{const body=r.base64Encoded?Buffer.from(r.body,"base64").toString():r.body;
 const row=http.find(x=>x.request===p.requestId);
 if(row){try{const data=JSON.parse(body);if(safeCodes.has(data.code))row.code=data.code;
 if(data.state==="roleSelectionRequired"||data.state==="authenticated")row.state=data.state;}catch{}}
 if(u.endsWith("/csrf")){try{const token=JSON.parse(body).requestToken;if(typeof token==="string"&&token.length)sensitive.add(token)}catch{}}else scan(body);
 }).catch(()=>{});}
 };
 for(const domain of ["Runtime","Page","Network"])await cmd(domain+".enable");
 await cmd("Page.addScriptToEvaluateOnNewDocument",{source:fallback?"window.WebSocket=undefined;":`{const w=WebSocket;window.WebSocket=class extends w {constructor(...a){super(...a);if(new URL(a[0]).pathname==='/_blazor')window.ownedSocket=this;}}}`});
 const ev=async(expression)=>{const r=await cmd("Runtime.evaluate",{expression,returnByValue:true,awaitPromise:true});if(r.exceptionDetails)throw Error("browser expression");return r.result.value;};
 const body=()=>ev("document.body?.innerText");
 const nav=s=>cmd("Page.navigate",{url:base+s});
 const loginReady=()=>ev("location.pathname==='/login' && !location.search && !!document.querySelector('#acc') && !!document.querySelector('#pwd') && !!document.querySelector('.lf-submit:not([disabled])')");
 const ready=()=>wait(loginReady,"login route and active credentials submit");
 const diagnose=async()=>({
  ...(await ev(`({
    path: ["/login","/reviewer","/admin"].includes(location.pathname) ? location.pathname : "(other)",
    view: location.search==="?view=identity" ? "identity" : "login-or-other",
    credentialsForm: Boolean(document.querySelector("#acc")&&document.querySelector("#pwd")),
    submitEnabled: Boolean(document.querySelector(".lf-submit:not([disabled])")),
    roleChoice: Boolean(Array.from(document.querySelectorAll("button")).some(x=>x.innerText.includes("醫療／資料審核人員"))),
    authenticatedIdentityRendered: Boolean(document.querySelector(".ia-user-name")),
    logoutEnabled: Boolean(document.querySelector("button[aria-label=登出]:not([disabled])")),
    webSocketOpen: window.ownedSocket?.readyState===1
  })`).catch(()=>({documentProbeUnavailable:true}))),
  documentSerial,fullNavigationObserved:documentSerial>documentBaseline,socketHandshakes,pollMessages,authHttp:http.map(({request,sequence,...safe})=>safe),
  pendingCookiePresent:await cmd("Network.getCookies",{urls:[base]})
   .then(r=>r.cookies.some(c=>c.name==="__Host-ImagingAI.DevRole")).catch(()=>null)
 });

 const fill=(u,p)=>ev("document.querySelector('#acc').value="+JSON.stringify(u)+";document.querySelector('#pwd').value="+JSON.stringify(p));
 const click=()=>ev("document.querySelector('.lf-submit').click();true");
 const press=async()=>{await cmd("Page.bringToFront");await ev("document.querySelector('#pwd').focus();true");for(const type of ["rawKeyDown","char","keyUp"])await cmd("Input.dispatchKeyEvent",{type,key:"Enter",code:"Enter",text:type==="char"?"\r":"",windowsVirtualKeyCode:13});};
 const req=(u)=>ev("fetch("+JSON.stringify(u)+").then(r=>r.status)");
 const expectRole=(user,role)=>wait(()=>ev(`location.pathname==="${role==="SYSTEM_ADMIN"?"/admin":"/reviewer"}" &&
   document.querySelector(".ia-user-name")?.textContent.trim()===${JSON.stringify(user)} &&
   document.querySelector(".ia-brand-sub")?.textContent.trim()===${JSON.stringify(role==="SYSTEM_ADMIN"?"系統管理／維護人員":"醫療／資料審核人員")} &&
   document.body.innerText.includes("目前業務功能尚未開放") &&
   !!document.querySelector("button[aria-label=登出]:not([disabled])")`),"trusted home and interactive logout control");

 const logout=async(test)=>{
  await cmd("Page.bringToFront");
  step(test,page,"wait for the identity page logout control","enabled logout control in established Circuit");
  await wait(()=>ev("document.querySelector('button[aria-label=登出]:not([disabled])')!==null"),"logout control");
  const start=httpSequence, documentBefore=documentSerial;documentBaseline=documentBefore;
  step(test,page,"click logout and await API response","logout POST returns 204 after CSRF bootstrap");
  await ev("document.querySelector('button[aria-label=登出]').click();true");
  await wait(()=>http.filter(x=>x.sequence>start).some(x=>x.endpoint==="/api/auth/logout" || (x.endpoint==="/api/auth/csrf"&&x.status!==200)),
      "logout or failed CSRF response");
  const outcome=http.filter(x=>x.sequence>start).find(x=>x.endpoint==="/api/auth/logout");
  assert.equal(outcome?.status,204);
  step(test,page,"verify full navigation after 204","new document at /login without identity view");
  await wait(async()=>documentSerial>documentBefore&&await ev("location.pathname==='/login'&&!location.search"),"anonymous full navigation");
  step(test,page,"verify new anonymous Circuit readiness","account and password fields visible and login submit enabled");
  await ready();
  step(test,page,"verify server-side session state","GET me returns 401");
  assert.equal(await req("/api/auth/me"),401);
 };
 const page={cmd,ev,body,nav,ready,fill,click,press,req,expectRole,logout,diagnose,transport,
 watchMockInputs:(...values)=>{mockInputs=values;mockObserved.clear();},mockInputSeen:value=>mockObserved.has(value),incomingFrames:()=>incomingFrames,documents:()=>documentSerial,sequence:()=>httpSequence,markDocument:()=>{documentBaseline=documentSerial;},responsesAfter:(since,endpoint)=>http.filter(x=>x.sequence>since&&x.endpoint===endpoint),handshakes:()=>socketHandshakes,close:()=>{lifecycle.explicitClose=true;ws.close();}};
 return page;
 };
}
async function runPhase52Mock(){
 const {createServer}=await import("node:http");
 const root=await mkdtemp(path.join(os.tmpdir(),"ImagingAI52-Mock-"));
 let hits=0,web;
 const monitor=createServer((_,res)=>{hits++;res.writeHead(418).end();});
 try{
   await new Promise((ok,no)=>{monitor.once("error",no);monitor.listen(0,"127.0.0.1",ok);});
   const target="http://127.0.0.1:"+monitor.address().port+"/";
   assert.equal(await fetch(target).then(r=>r.status),418);
   const project=path.resolve("frontend/ImagingAI.Web");
   const env=Object.fromEntries(Object.entries(process.env).filter(([key])=>/^(SYSTEMROOT|WINDIR|PATH|PROGRAMFILES|USERPROFILE)$/i.test(key)));
   web=spawn("dotnet",[path.join(project,"bin/Debug/net8.0/ImagingAI.Web.dll"),"--urls",base,"--contentRoot",project],{
     cwd:root,windowsHide:true,stdio:"ignore",env:{...env,APPDATA:root,LOCALAPPDATA:root,TEMP:root,TMP:root,
       ASPNETCORE_ENVIRONMENT:"Development",DOTNET_ENVIRONMENT:"Development",Auth__EnableDevelopmentLogin:"false",
       ApiSettings__BaseUrl:target,ReverseProxy__Clusters__backend__Destinations__destination1__Address:target}});
   await wait(async()=>(await fetch(base+"/login")).ok,"Mock HTTPS readiness");
   const page=await (await profile(17452))();
   activePage=page;
   const has=text=>page.ev("document.body.innerText.includes("+JSON.stringify(text)+")");
   const click=text=>page.ev("Array.from(document.querySelectorAll('button')).find(b=>b.textContent.trim()==="+JSON.stringify(text)+").click();true");
   const set=async(selector,value)=>{
     await page.ev("document.querySelector("+JSON.stringify(selector)+").focus();true");
     await page.cmd("Input.insertText",{text:value});
   };
   const nav=route=>page.ev("Array.from(document.querySelectorAll('.ia-nav a')).find(a=>a.pathname==="+JSON.stringify(route)+").click();true");
   const checkNoOutbound=async(label,run)=>{
     const before=hits;
     try{await run();}
     finally{console.log("Phase52 Mock "+label+" outbound delta="+(hits-before));}
     assert.equal(hits,before);
   };
   const login=async(label,user,route)=>checkNoOutbound("login "+route,async()=>{
     const previousFrames=page.incomingFrames();
     await page.nav("/login");await page.ready();await page.cmd("Page.bringToFront");
     await wait(async()=>{
       if(await has("請聯絡系統管理人員重設密碼。"))return true;
       if(page.incomingFrames()>previousFrames)await click("忘記密碼？");
       return false;
     },"Mock Circuit callback completed");
     const password="isolated-mock-input";
     page.watchMockInputs(user,password);
     await page.ev("const input=document.querySelector('#acc');input.focus();input.value="+
       JSON.stringify(user)+";input.dispatchEvent(new InputEvent('input',{bubbles:true}));true");
     await wait(()=>page.mockInputSeen(user),"Mock account reached Circuit");
     await set("#pwd",password);
     await wait(()=>page.mockInputSeen(password),"Mock password reached Circuit");
     await page.ready();
     await click("下一步");await wait(()=>has("輸入驗證碼"),"Mock OTP");
     step("Phase52 Mock",page,"bind Mock OTP cells","each digit accepted by the interactive Circuit");
     for(let i=0;i<6;i++){
       await set(".lf-otp:nth-child("+(i+1)+")",String(i+1));
       await wait(()=>page.ev("Array.from(document.querySelectorAll('.lf-otp')).slice(0,"+
         (i+1)+").every(x=>x.value.length===1) && "+
         (i<5?"document.activeElement===document.querySelectorAll('.lf-otp')["+(i+1)+"]":"true")),
       "Mock OTP digit accepted");
     }
     step("Phase52 Mock",page,"verify Mock OTP","role chooser displayed");
     await click("驗證並登入");await wait(()=>has("驗證成功"),"Mock role choice");
     await click(label);
     await wait(()=>page.ev("location.pathname==="+JSON.stringify(route)+" && !!document.querySelector('.ia-user-name')"),"Mock role home");
   });
   step("Phase52 Mock",page,"reviewer upload and exceptions","synthetic case, no outbound API");
   await login("醫療／資料審核人員","phase52-mock-reviewer","/reviewer");
   step("Phase52 Mock",page,"inspect exception queue","Mock queue loaded without outbound requests");
   await checkNoOutbound("exceptions",async()=>{await nav("/reviewer/exceptions");await wait(()=>has("異常佇列"),"Mock exceptions");});
   await checkNoOutbound("upload",async()=>{
   step("Phase52 Mock",page,"submit synthetic upload","Mock upload creates a local job");
   await nav("/reviewer/upload");await wait(()=>has("上傳並建立處理任務"),"Mock upload");
   const selectFile=()=>page.ev("("+(() => {
      const input=document.querySelector("input.drop-input[type=file]");
      // .NET 8 InputFile sets this counter when its JS change listener is installed.
      // Static markup can appear before that interactive initialization.
      if (!(input instanceof HTMLInputElement) || !input.isConnected || input.disabled ||
          !Number.isInteger(input._blazorInputFileNextFileId)) return null;
      const before=input._blazorInputFileNextFileId;
      const transfer=new DataTransfer();
      transfer.items.add(new File(["synthetic fixture"],"phase52-synthetic.pdf",{type:"application/pdf"}));
      let changes=0;
      input.addEventListener("change",()=>changes++,{once:true,capture:true});
      input.files=transfer.files;
      input.dispatchEvent(new Event("change",{bubbles:true}));
      return {current:input.isConnected && input===document.querySelector("input.drop-input[type=file]"),
         fileCount:input.files.length,changes,processed:input._blazorInputFileNextFileId===before+1};
   }).toString()+")()");
   await wait(()=>page.ev(`{
      const input=document.querySelector("input.drop-input[type=file]");
      !!input?.isConnected && !input.disabled && Number.isInteger(input._blazorInputFileNextFileId);
   }`),"interactive Mock InputFile");
   const selection=await selectFile();
   assert.deepEqual(selection,{current:true,fileCount:1,changes:1,processed:true});
   await wait(()=>has("phase52-synthetic.pdf"),"synthetic file bound to upload form");
   await set("#mrn","PHASE52");
   await click("上傳並建立處理任務");
   await wait(()=>has("已建立 1 筆處理任務"),"Mock job created");
   });
   await page.ev("document.querySelector('button[aria-label=登出]').click();true");await page.ready();
   step("Phase52 Mock",page,"administrator, FHIR and API test","local Mock operations only");
   await login("系統管理／維護人員","phase52-mock-admin","/admin");
   await checkNoOutbound("admin users",async()=>{await nav("/admin/users");await wait(()=>has("使用者與角色權限"),"Mock users");});
   await checkNoOutbound("FHIR",async()=>{
   await nav("/admin/settings");await wait(()=>has("測試連線"),"Mock FHIR");
   await page.ev("{const input=document.querySelector('#fhir-url');input.value="+JSON.stringify(target)+";input.dispatchEvent(new Event('change',{bubbles:true}));true}");
   await click("測試連線");await wait(()=>has("Mock 模式未執行 FHIR 連線測試"),"Mock FHIR skipped");
   });
   await checkNoOutbound("api-test",async()=>{
   await page.nav("/api-test");await wait(()=>has("測試後端連線"),"Mock API test page");
   await wait(async()=>{if(await has("Mock 模式未執行後端連線測試"))return true;await click("測試後端連線");return false;},"Mock API test skipped");
   assert.equal(await page.req("/api/auth/me"),404);
   });
   assert.equal(hits,1);
   console.log("PASS Phase52 Mock UI and Loopback monitor; calibration=1; outbound API/FHIR delta=0");
   page.close();
 }finally{
   console.log("Phase52 Mock monitor total="+hits);
   if(web&&web.exitCode===null&&web.signalCode===null){
     const exited=new Promise(ok=>web.once("exit",ok));web.kill();await exited;
   }
   if(monitor.listening)await new Promise(ok=>monitor.close(ok));
   await rm(root,{recursive:true,force:true,maxRetries:4,retryDelay:250});
 }
}

const lineReader=(await import("node:readline")).createInterface({input:process.stdin});
let otp=null;
lineReader.on("line", line=>{otp=line; if (/^[0-9]{6}$/.test(line)) sensitive.add(line);});
try {
 if(mockMode){await runPhase52Mock();}
 else {
 const a=await profile(17446),p=await a();
 const pass="phase75-test-password";sensitive.add(pass);
 const apiStatus=async(path,method="GET")=>p.ev("fetch("+JSON.stringify(path)+",{method:"+JSON.stringify(method)+",redirect:'manual'}).then(r=>r.status)");
 const enterOtp=async()=>{await wait(()=>otp!==null,"fake sender delivery"); await p.ev(`{
 const fields=document.querySelectorAll('[data-otp-digit]');
 const clipboard=new DataTransfer();
 clipboard.setData('text/plain',${JSON.stringify(otp)});
 fields[0].dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:clipboard}));
 if(Array.from(fields,x=>x.value).join('')!==${JSON.stringify(otp)})throw new Error('OTP paste did not populate six cells');
 true;
 }`);};
 const start=async(user="413570452")=>{otp=null;await p.fill(user,pass);await p.click();
 await wait(()=>p.ev("document.querySelectorAll('[data-otp-digit]').length===6 && !!document.querySelector('button[type=submit]:not(:disabled)')"),"OTP UI");};
 if(process.argv.includes("admin-writes")){
   step("Admin writes through YARP",p,"sign in as synthetic dual-role administrator","actual SYSTEM_ADMIN session");
   await p.nav("/login");await p.ready();
   await start("413570452");await enterOtp();await p.click();
   await wait(()=>p.ev("document.body.innerText.includes('角色選擇剩餘')"),"admin role picker");
   const clickText=text=>p.ev(`[...document.querySelectorAll('button')].find(b=>b.textContent.trim()===${JSON.stringify(text)}).click();true`);
   await clickText("系統管理／維護人員");await p.expectRole("413570452","SYSTEM_ADMIN");
   await p.nav("/admin/users");
   await wait(()=>p.ev("document.body.innerText.includes('fixture-beta')"),"admin write fixtures");
   await p.ev(`{
      window.adminWriteStatuses=[];
      const request=window.fetch.bind(window);
      window.fetch=async (url,options)=>{
         const response=await request(url,options);
         if(typeof url==='string' && url.startsWith('/api/admin/'))
            window.adminWriteStatuses.push({url,status:response.status});
         return response;
      };true;
   }`);
   await p.ev(`{
     const row=[...document.querySelectorAll('tr')].find(r=>r.textContent.includes('fixture-beta'));
     [...row.querySelectorAll('button')].find(b=>b.textContent.trim()==='編輯').click();true;
   }`);
   await wait(()=>p.ev("!!document.querySelector('#admin-create-email')"),"reviewer edit form");
   const fill=(selector,value)=>p.ev(`{
      const field=document.querySelector(${JSON.stringify(selector)});
      field.value=${JSON.stringify(value)};
      field.dispatchEvent(new Event('input',{bubbles:true}));true;
   }`);
   await fill("#user-display","Fixture edited name");
   await fill("#admin-create-email","changed@example.invalid");
   await wait(()=>p.ev("!!document.querySelector('#admin-create-password')"),"sensitive password prompt");
   assert.ok(await p.ev(`document.querySelector('[autocomplete="section-adminstepup username"]').value==='413570452'`));
   step("Admin writes through YARP",p,"submit the actual name and Email form","wrong password is identified, correct password reaches OTP");
   await fill("#admin-create-password","different-fixture-password");await clickText("儲存");
   await wait(()=>p.ev("document.body.innerText.includes('目前登入管理員的密碼驗證失敗')"),"specific password rejection");
   otp=null;
   await fill("#admin-create-password",pass);await clickText("儲存");
   await wait(()=>otp!==null,"OTP delivered to the signed-in administrator fixture");
   await wait(()=>p.ev("!!document.querySelector('#admin-create-otp')"),"proxied Step-up OTP prompt");
   await wait(()=>p.ev("[...document.querySelectorAll('button')].some(b=>b.textContent.trim()==='儲存' && !b.disabled)"),
      "Step-up submit ready");
   await fill("#admin-create-otp",otp);await clickText("儲存");
   try {
      await wait(()=>p.ev("document.body.innerText.includes('未能確認操作結果')"),"edit reaches unavailable isolated write store");
   } catch (error) {
      const statuses = await p.ev("window.adminWriteStatuses.filter(r=>r.url==='/api/admin/users/2/step-up' || r.url==='/api/admin/users/2/security')");
      console.log("Management response statuses",JSON.stringify(statuses));
      throw error;
   }
   assert.deepEqual(await p.ev(`window.adminWriteStatuses.filter(r=>r.url==='/api/admin/users/2/step-up' ||
      r.url==='/api/admin/users/2/security').map(r=>[r.url,r.status])`),[
      ["/api/admin/users/2/step-up",403],["/api/admin/users/2/step-up",204],
      ["/api/admin/users/2/step-up",204],["/api/admin/users/2/security",503]
   ]);
   await clickText("取消");
   await wait(()=>p.ev("!document.querySelector('#admin-create-email')"),"proxied cancellation");

   const tag=await p.ev("fetch('/api/admin/users/2').then(r=>r.headers.get('ETag'))");
   assert.ok(tag);
   const send=(path,method,body,etag=null,csrf=true)=>p.ev(`(async()=>{
      const headers={'Content-Type':'application/json'};
      if(${csrf}) {
         const bootstrap=await fetch('/api/admin/csrf',{cache:'no-store'});
         if(!bootstrap.ok)return {status:bootstrap.status};
         headers['X-ADMIN-CSRF-TOKEN']=(await bootstrap.json()).token;
      }
      if(${JSON.stringify(etag)})headers['If-Match']=${JSON.stringify(etag)};
      const response=await fetch(${JSON.stringify(path)},{method:${JSON.stringify(method)},
         credentials:'same-origin',headers,body:JSON.stringify(${JSON.stringify(body)})});
      const problem=response.status===403?await response.json():null;
      return {status:response.status,code:problem?.code??null};
   })()`);
   const stepPath="/api/admin/users/2/step-up", putPath="/api/admin/users/2/security";
   assert.equal((await send("/api/admin/users/2","PUT",{displayName:"Fixture"},tag)).status,503);
   assert.deepEqual(await send(stepPath,"POST",{cancel:true},null,false),{status:403,code:"invalid_admin_csrf"});
   assert.equal((await send(putPath,"PUT",{operation:"USER_RESET_MFA"})).status,428);
   assert.equal(await apiStatus(stepPath,"PUT"),404);
   assert.equal(await apiStatus(putPath,"PATCH"),404);
   const changes=[
      {operation:"USER_EDIT",displayName:"Fixture",primaryRoleCode:"SYSTEM_ADMIN",secondaryRoleCode:"MEDICAL_REVIEWER"},
      {operation:"USER_EDIT",displayName:"Fixture",primaryRoleCode:"MEDICAL_REVIEWER",email:"replacement@example.invalid"},
      {operation:"USER_ACTIVE",isActive:true},{operation:"USER_ACTIVE",isActive:false},
      {operation:"USER_RESET_MFA"}
   ];
   for(const [index,change] of changes.entries()) {
      if(index===2)await writeFile(process.env.PHASE77_CONTROL+".rate-window","on",{flag:"wx"});
      step("Admin writes through YARP",p,change.operation,"password, OTP and final PUT reach their correct phases");
      otp=null;
      assert.equal((await send(stepPath,"POST",{change,password:pass},tag)).status,204);
      await wait(()=>otp!==null,"synthetic management OTP");
      if(change.operation==="USER_RESET_MFA") {
         const wrong=otp==="000000"?"000001":"000000";
         assert.deepEqual(await send(stepPath,"POST",{change,code:wrong},tag),{status:403,code:"step_up_code_rejected"});
      }
      assert.equal((await send(stepPath,"POST",{change,code:otp},tag)).status,204);
      assert.equal((await send(putPath,"PUT",change,tag)).status,503);
      assert.equal((await send(stepPath,"POST",{cancel:true})).status,204);
   }
   const user={username:"fixture.new",displayName:"Fixture",primaryRoleCode:"MEDICAL_REVIEWER",email:"new@example.invalid"};
   otp=null;
   assert.equal((await send("/api/admin/users/create-step-up","POST",{user,password:pass})).status,204);
   await wait(()=>otp!==null,"synthetic create OTP");
   assert.equal((await send("/api/admin/users/create-step-up/verify","POST",{user,code:otp})).status,204);
   assert.equal((await send("/api/admin/users","POST",user)).status,503);
   console.log("PASS HTTPS 7018 -> YARP -> HTTPS 7090 management flow and real form Step-up; isolated datastore unavailable, no writes");
   p.close();
 }else if(process.argv.includes("admin-users")){
   const {unlink}=await import("node:fs/promises");
   const blocked=["/api/admin/users","/api/admin/users/1","/api/admin/roles"];
   step("Phase8410",p,"open login and probe anonymous management routes","all management GETs return 401");
   await p.nav("/login");await p.ready();
   for(const route of blocked)assert.equal(await apiStatus(route),401);
   step("Phase8410",p,"complete synthetic administrator login","administrator home");
   await start("413570438");await enterOtp();await p.click();
   await p.expectRole("413570438","SYSTEM_ADMIN");
   await wait(()=>p.ev("!!document.querySelector('.ia-shell--admin')"),"admin home");
   step("Phase8410",p,"open users from verified administrator session","fixture rows rendered");
   await p.nav("/admin/users");
   const has=text=>p.ev("document.body.innerText.includes("+JSON.stringify(text)+")");
   const change=(selector,value)=>p.ev(`{
      const field=document.querySelector(${JSON.stringify(selector)});
      field.value=${JSON.stringify(value)};
      field.dispatchEvent(new Event('change',{bubbles:true}));true;
   }`);
   await wait(()=>has("fixture-gamma"),"read-only admin list");
   assert.ok(await has("合成姓名") && await has("Fixture Reviewer") && await has("***@***"));
   assert.ok(await has("待驗證") && await has("未綁定") && await has("已驗證"));
   assert.ok(await has("MFA 已驗證"));
   await p.ev(`{
      window.adminRequests=[];
      const send=window.fetch.bind(window);
      window.fetch=(url,options)=>{if(String(url).startsWith('/api/admin/'))
           window.adminRequests.push({url:String(url),method:options?.method??'GET'});return send(url,options);};true;
   }`);
   await p.ev("document.querySelector('summary').click();true");
   await wait(()=>p.ev("document.querySelector('details[open]')?.innerText.includes('待驗證')"),"admin detail");
   assert.ok(await p.ev("window.adminRequests.some(r=>r.url==='/api/admin/users/1')"));
   await change("#role-filter","MEDICAL_REVIEWER");
   await wait(async()=>await has("fixture-beta") && !(await has("fixture-gamma")),"role filter");
   await change(".toolbar label select","false");
   await wait(async()=>await has("fixture-beta") && !(await has("fixture-alpha")),"inactive filter");
   await change(".toolbar label select","");await change("#role-filter","");
   await wait(()=>has("fixture-gamma"),"clear filters");
   await change(".users .toolbar:last-child select","2");
   await wait(async()=>await has("fixture-beta") && !(await has("fixture-gamma")),"first paginated page");
   await change(".users input[type=number]","2");
   await wait(()=>has("fixture-gamma"),"second paginated page");
   const hideLastRow=process.env.PHASE77_CONTROL+".hide-last-row";
   await writeFile(hideLastRow,"on",{flag:"wx"});
   try {
      await change(".users input[type=number]","2");
      await wait(async()=>await has("fixture-beta") &&
         await p.ev("document.querySelector('.users input[type=number]')?.value==='1'"),
         "empty last page returns to the last available page");
   } finally { await unlink(hideLastRow); }
   await change("#user-search","合成");
   await wait(()=>has("fixture-alpha"),"display name search");
   await change("#user-search","alpha");
   await wait(()=>p.ev("window.adminRequests.some(r=>r.url.includes('search=alpha'))"),"slow request started");
   await change("#user-search","beta");
   await wait(()=>has("fixture-beta"),"latest search");
   await delay(1500);
   assert.ok(await has("fixture-beta") && !(await has("fixture-alpha")));
   assert.ok(await p.ev(`[...document.querySelectorAll('button')].filter(b=>
       ['新增使用者','編輯','重設 MFA'].includes(b.textContent.trim())).every(b=>{b.click();return b.disabled;})`));
   assert.ok(await p.ev("window.adminRequests.every(r=>r.method==='GET')"));
   for(const route of blocked){
      assert.equal(await apiStatus(route),200);
      for(const method of ["POST","PUT","PATCH","DELETE"])assert.equal(await apiStatus(route,method),404);
   }
   assert.equal(await apiStatus("/api/admin/users/1/extra"),404);
   assert.equal(await apiStatus("/admin/audit"),404);
   const marker=process.env.PHASE77_CONTROL+(process.env.PHASE85_CHECK==="version"?".auth-version":".disabled");
   await writeFile(marker,"on",{flag:"wx"});
   try{
     assert.equal(await apiStatus(blocked[0]),401);
     await wait(async()=>!(await has("fixture-beta")) && !(await has("fixture-alpha")),"session revalidation removes admin data",72000);
   }finally{await unlink(marker);}
   const reviewer=await (await profile(17447))();
   await reviewer.nav("/login");await reviewer.ready();
   otp=null;await reviewer.fill("413570359",pass);await reviewer.click();
   await wait(()=>otp!==null,"reviewer fixture OTP");
   await wait(()=>reviewer.ev("document.querySelectorAll('[data-otp-digit]').length===6"),"reviewer OTP UI");
   await reviewer.ev(`{const f=document.querySelector('[data-otp-digit]');const t=new DataTransfer();
      t.setData('text/plain',${JSON.stringify(otp)});f.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:t}));true;}`);
   await reviewer.click();await reviewer.expectRole("413570359","MEDICAL_REVIEWER");
   assert.ok(await reviewer.ev("document.body.innerText.includes('MFA 已驗證')"));
   assert.equal(await reviewer.ev("fetch('/admin/users',{redirect:'manual'}).then(r=>r.status)"),403);
   assert.equal(await reviewer.ev("fetch('/api/admin/users').then(r=>r.status)"),403);
   await reviewer.logout("reviewer");reviewer.close();p.close();
   console.log("PASS Phase8410 Chromium admin list/detail, filters, paging, race, disabled writes, role rejection and session removal");
 }else if(process.argv.includes("completion")){
   const {unlink,readFile,access}=await import("node:fs/promises");
   const scope=process.env.PHASE77_CONTROL;
   const tabs=await profile(17447), mutations=await profile(17448);
   const sole=await tabs(), third=await mutations();
   const begin=async(page,user)=>{
     otp=null;await page.fill(user,pass);await page.click();
     await wait(()=>page.ev("document.querySelectorAll('[data-otp-digit]').length===6"),"OTP prompt");
     await wait(()=>otp!==null,"OTP delivered");
   };
   const finish=async(page)=>{
     const code=otp;
     await wait(()=>page.ev(`{
       const f=document.querySelectorAll('[data-otp-digit]');if(f.length!==6)false;
       else{
        const data=new DataTransfer();data.setData('text/plain',${JSON.stringify(code)});
        f[0].dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:data}));
        Array.from(f,x=>x.value).join('')===${JSON.stringify(code)};
       }
     }`),"OTP paste ready");
     await page.click();
   };
   const cookies=async(page)=> (await page.cmd("Network.getCookies",{urls:[base]})).cookies;
   const get=(page,name)=>page.ev("import('/js/devAuth.js').then(api=>api["+JSON.stringify(name)+"]()).then(r=>r.status)");
   const post=(page,operation,body,token)=>page.ev(`
     (async()=>{const api=await import('/js/devAuth.js');
       const token=${JSON.stringify(token??null)}??(await api.getCsrf()).json.requestToken;
       return fetch('/api/auth/'+${JSON.stringify(operation)},{method:'POST',
         headers:{'Content-Type':'application/json','X-CSRF-TOKEN':token},
         body:JSON.stringify(${JSON.stringify(body)})
       }).then(r=>r.status);
     })()`);
   const restoreCookie=(page,c)=>page.cmd("Network.setCookie",{name:c.name,value:c.value,url:base,path:"/",secure:true,httpOnly:true});
   const readyRole=page=>wait(()=>page.ev("document.body.innerText.includes('角色選擇剩餘')"),"role selection");
   if(process.env.PHASE52_CHECK==="credentials"){
     const count=async()=>Number(await readFile(scope+".otp-count","utf8"));
     const rejectLogin=async(user,password,label)=>{
       step("Phase52 credentials",p,label,"401 before OTP, no send or formal identity");
       await p.nav("/login");await p.ready();
       const before=await count(), sequence=p.sequence();
       await p.fill(user,password);await p.click();
       await wait(()=>p.responsesAfter(sequence,"/api/auth/login").some(r=>r.code),"sanitized login response");
       const outcome=p.responsesAfter(sequence,"/api/auth/login").at(-1);
       assert.equal(outcome.status,401);assert.equal(outcome.code,"invalid_credentials");
       assert.equal(await p.ev("document.querySelectorAll('[data-otp-digit]').length"),0);
       assert.equal((await cookies(p)).some(c=>["__Host-ImagingAI.DevOtp","__Host-ImagingAI.DevAuth","__Host-ImagingAI.DevRole"].includes(c.name)),false);
       assert.equal(await get(p,"me"),401);
       for(const path of ["/admin","/reviewer"])
         assert.equal(await p.ev("fetch("+JSON.stringify(path)+",{redirect:'manual'}).then(r=>r.type)"),"opaqueredirect");
       assert.equal(await p.ev("!!document.querySelector('.ia-user-name')"),false);
       assert.equal((await count())-before,0);
       console.log("PASS Phase52 "+label+" HTTP 401, Fake OTP delta=0");
     };
     await assert.rejects(access(scope+".disabled"),{code:"ENOENT"});
     await writeFile(scope+".disabled","on",{flag:"wx"});
     try {await rejectLogin("413570438",pass,"disabled account with correct password");}
     finally {await unlink(scope+".disabled");}
     await rejectLogin("413570438","synthetic-wrong-password","wrong password");
     await rejectLogin("dev_uploader",pass,"service account");
     step("Phase52 credentials",p,"same account re-enabled","normal OTP and formal administrator");
     await begin(p,"413570438");await finish(p);await p.expectRole("413570438","SYSTEM_ADMIN");
     assert.equal(await apiStatus("/admin/users"),200);
     for(const path of ["/admin/audit","/admin/settings"])assert.equal(await apiStatus(path),404);
     assert.equal(await apiStatus("/reviewer"),403);
     await p.logout("enabled administrator");
     await begin(p,"413570359");await finish(p);await p.expectRole("413570359","MEDICAL_REVIEWER");
     for(const path of ["/reviewer/upload","/reviewer/exceptions","/reviewer/review","/reviewer/structured-data"])
       assert.equal(await apiStatus(path),404);
     assert.equal(await apiStatus("/admin"),403);
     await p.logout("reviewer");
     assert.equal(leaks,0);
     console.log("PASS Phase52 re-enabled administrator and reviewer login; closed routes");
     p.close();sole.close();third.close();
   }else if(process.env.PHASE52_CHECK==="email"){
     const marker=scope+".email-unverified";
     await assert.rejects(access(marker),{code:"ENOENT"});
     step("Phase52 Circuit",third,"verified account enters protected admin","active formal session");
     await third.nav("/login");await third.ready();
     await begin(third,"413570438");await finish(third);await third.expectRole("413570438","SYSTEM_ADMIN");
     assert.equal(await get(third,"me"),200);
     const old=(await cookies(third)).find(c=>c.name==="__Host-ImagingAI.DevAuth");
     assert.ok(old);
     const changedAt=Date.now();
     await writeFile(marker,"on",{flag:"wx"});
     try{
       step("Phase52 Circuit",third,"remove synthetic Email verification","401 and protected content removed");
       assert.equal(await get(third,"me"),401);
       console.log("Phase85 Circuit after backend 401 "+JSON.stringify(third.transport()));
       await wait(()=>third.ev("!document.querySelector('.ia-user-name,.ia-shell--admin,.ia-shell--reviewer')"),"Email revocation removes protected content",72000);
       console.log("PASS Phase52 Email revocation removed Circuit content; elapsed "+(Date.now()-changedAt)+" ms");
       const handshake=third.handshakes();
       if(await third.ev("window.ownedSocket?.readyState===1")){
         await third.ev("window.ownedSocket.close(4001);true");
         await wait(()=>third.handshakes()>handshake,"replacement Circuit transport",30000);
       }
       assert.equal(await third.ev("!!document.querySelector('.ia-user-name')"),false);
     }finally{await unlink(marker);}
     await assert.rejects(access(marker),{code:"ENOENT"});
     await restoreCookie(third,old);
     assert.equal(await get(third,"me"),401);
     await third.nav("/login");await third.ready();await begin(third,"413570438");await finish(third);
     await third.expectRole("413570438","SYSTEM_ADMIN");
     assert.equal(leaks,0);
     console.log("PASS Phase52 restored verification rejects old cookie and permits fresh login; marker removed");
     p.close();sole.close();third.close();
   }else{
   step("C3",p,"reload role-selection document","old role ticket rejected");
   await p.nav("/login");await p.ready();await begin(p,"413570452");await finish(p);await readyRole(p);
   const oldRole=(await cookies(p)).find(c=>c.name==="__Host-ImagingAI.DevRole");assert.ok(oldRole);
   await p.nav("/login");await p.ready();
   assert.equal((await cookies(p)).some(c=>c.name===oldRole.name),false);
   await restoreCookie(p,oldRole);
   assert.equal(await post(p,"select-role",{roleCode:"MEDICAL_REVIEWER"}),401);
   console.log("PASS C3.1 role-selection reload cancels the old ticket");

   step("C3",sole,"return after OTP and replay the old OTP cookie","spent OTP cannot issue another Session");
   await sole.nav("/login");await sole.ready();
   await begin(sole,"413570359");
   const oldOtp=(await cookies(sole)).find(c=>c.name==="__Host-ImagingAI.DevOtp");assert.ok(oldOtp);
   const spent=otp;
   const otpDocument=sole.documents();
   await finish(sole);await sole.expectRole("413570359","MEDICAL_REVIEWER");
   await sole.ev("history.back();true");
   await wait(()=>sole.documents()>otpDocument+1,"browser back after OTP");
   assert.equal(await get(sole,"me"),200);
   assert.equal(await sole.ev("document.querySelectorAll('[data-otp-digit]').length"),0);
   await sole.nav("/reviewer");await sole.expectRole("413570359","MEDICAL_REVIEWER");await sole.logout("return-test logout");
   await restoreCookie(sole,oldOtp);
   assert.equal(await post(sole,"otp/verify",{code:spent}),401);
   assert.equal(await get(sole,"me"),401);
   console.log("PASS C3.2 browser back after OTP does not recreate the OTP stage; replay denied");

   const adminLogin=async(page)=>{
     await page.nav("/login");await page.ready();await begin(page,"413570438");await finish(page);
     await page.expectRole("413570438","SYSTEM_ADMIN");
   };
   const network=(page,offline)=>page.cmd("Network.emulateNetworkConditions",{offline,latency:0,downloadThroughput:-1,uploadThroughput:-1});
   const socketReconnect=async(page,socketCount)=>wait(async()=>page.handshakes()>socketCount &&
      await page.ev("window.ownedSocket?.readyState===1"),"replacement WebSocket",30000);
   step("C3",third,"healthy Circuit reconnect","same document and valid identity");
   await adminLogin(third);
   const doc=third.documents(), count=third.handshakes();
   await third.ev("window.ownedSocket.close(4001);true");
   await socketReconnect(third,count);
   assert.equal(third.documents(),doc);assert.equal(await get(third,"me"),200);
   await third.expectRole("413570438","SYSTEM_ADMIN");await third.logout("healthy reconnect logout");
   console.log("PASS C3.3 healthy WebSocket reconnect retains the same valid Circuit");

   for(const [label,suffix] of [["C3.4","disabled"],["C3.5","changed-role"]]){
     step("C3",third,label+" mutate account while disconnected","stale identity removed and old ticket denied");
     await adminLogin(third);
     const sockets=third.handshakes();
     await network(third,true);
     await third.ev("window.ownedSocket.close(4001);true");
     await wait(()=>third.ev("window.ownedSocket?.readyState===3"),"browser socket disconnected");
     const changedAt=Date.now();
     await writeFile(scope+"."+suffix,"on",{flag:"wx"});
     try{
       await network(third,false);
       await socketReconnect(third,sockets);
       await wait(()=>third.ev("!document.querySelector('.ia-user-name,.ia-shell--admin,.ia-shell--reviewer')"),
         "revoked reconnect removes protected identity",72000);
       assert.equal(await get(third,"me"),401);
     }finally{await unlink(scope+"."+suffix);await network(third,false);}
     assert.equal(await get(third,"me"),401);
     console.log("PASS "+label+" synthetic account mutation rejected old ticket and removed Circuit content; elapsed "+(Date.now()-changedAt)+" ms");
   }

   const other=await a();
   step("C3",p,"parallel selection in shared context","one selected role, one Session");
   await other.nav("/login");await other.ready();await p.nav("/login");await p.ready();
   await begin(p,"413570452");await finish(p);await readyRole(p);
   const token=await p.ev("import('/js/devAuth.js').then(x=>x.getCsrf()).then(r=>r.json.requestToken)");
   const results=await Promise.all([post(p,"select-role",{roleCode:"MEDICAL_REVIEWER"},token),
     post(other,"select-role",{roleCode:"SYSTEM_ADMIN"},token)]);
   assert.equal(results.filter(status=>status===200).length,1);
   assert.ok(results.every(status=>[200,400,401,403].includes(status)));
   const winner=results[0]===200?"MEDICAL_REVIEWER":"SYSTEM_ADMIN";
   for(const page of [p,other])
     assert.equal(await page.ev("import('/js/devAuth.js').then(x=>x.me()).then(r=>r.json.activeRoleCode)"),winner);
   assert.equal(leaks,0);
   console.log("PASS C3.6 concurrent distinct role selection produced one confirmation and one active role");
   p.close();sole.close();third.close();other.close();
   }
 }else if(process.argv.includes("outage")){
   const pending=await (await profile(17447))();
   await p.nav("/login");await p.ready(); await start("413570438");await enterOtp();await p.click();
   await p.expectRole("413570438","SYSTEM_ADMIN");
   const ticket=(await p.cmd("Network.getCookies",{urls:[base]})).cookies.find(c=>c.name==="__Host-ImagingAI.DevAuth");
   assert.ok(ticket?.value);
   await pending.nav("/login");await pending.ready();otp=null;await pending.fill("413570359",pass);await pending.click();
   await wait(()=>pending.ev("document.querySelectorAll('[data-otp-digit]').length===6"),"pending before outage");
   await wait(()=>otp!==null,"pending OTP fixture");
   const pendingCode=otp;
   const signal=process.env.PHASE77_CONTROL;
   const {readFile}=await import("node:fs/promises");
   const ack=async suffix=>{try{return Boolean(await readFile(signal+suffix,"utf8"));}catch(error){if(error.code==="ENOENT")return false;throw error;}};
   step("OTP API outage",p,"stop owned API, request protected page using old cookie","503 without redirect or protected page");
   const stoppedAt=Date.now();
   await writeFile(signal+".stop","stop",{flag:"wx"});
   await wait(()=>ack(".stopped"),"owned API exit and port release");
   const request=(path,cookie=false)=>fetch(base+path,{redirect:"manual",cache:"no-store",signal:AbortSignal.timeout(9000),
     headers:cookie?{Cookie:ticket.name+"="+ticket.value}:{}});
   assert.equal((await request("/login")).status,200);
   const httpStarted=Date.now(), failure=await request("/admin",true);
   assert.equal(failure.status,503);assert.equal(failure.headers.has("location"),false);
   assert.doesNotMatch(await failure.text(),/ia-shell--admin|ia-user-name/);
   console.log("PASS outage HTTP 503, Location absent, protected HTML absent; "+(Date.now()-httpStarted)+" ms");
   assert.equal((await request("/api/auth/me",true)).status,502);
   await pending.ev(`{const i=document.querySelector('[data-otp-digit]');i.value=${JSON.stringify(pendingCode)};i.dispatchEvent(new Event('input',{bubbles:true}));true;}`);
   await pending.click();
   await wait(()=>pending.ev("location.pathname==='/login'&&!!document.querySelector('#acc')"),"OTP outage returns to login");
   assert.equal((await pending.cmd("Network.getCookies",{urls:[base]})).cookies.some(c=>c.name==="__Host-ImagingAI.DevAuth"),false);
   await wait(()=>p.ev("!document.querySelector('.ia-user-name,.ia-shell--admin')"),"outage existing Circuit revalidation",72000);
   console.log("PASS outage existing Circuit removed protected tree; "+(Date.now()-stoppedAt)+" ms");
   await writeFile(signal+".restart","restart",{flag:"wx"});
   await wait(()=>ack(".restarted"),"owned API recovery");
   assert.equal((await request("/api/auth/me",true)).status,401);
   const sockets=p.handshakes();
   await p.ev("window.ownedSocket.close(4001);true");
   await wait(()=>p.handshakes()>sockets,"outage replacement WebSocket",18000);
   assert.equal(await p.ev("!!document.querySelector('.ia-user-name,.ia-shell--admin')"),false);
   console.log("PASS recovered API rejects old ticket and replacement transport leaves revoked Circuit anonymous");
   step("OTP API outage",p,"fresh login after isolated API recovery","new verified administrator session");
   await p.nav("/login");await p.ready();await start("413570438");await enterOtp();await p.click();
   await p.expectRole("413570438","SYSTEM_ADMIN");
   assert.equal(await apiStatus("/api/auth/me"),200);
   console.log("PASS recovered API accepts a fresh password and OTP login");
   p.close();pending.close();
 }else
 if(process.argv.includes("race")){
   const second=await a();
   await p.nav("/login"); await p.ready(); await second.nav("/login"); await second.ready();
   step("OTP shared browser context",p,"replace challenge from a second tab","first code fails, one parallel verification succeeds");
   await start("413570438");
   await wait(()=>otp!==null,"first OTP delivery");const first=otp;
   otp=null;await second.fill("413570438",pass);await second.click();
   await wait(()=>second.ev("document.querySelectorAll('[data-otp-digit]').length===6"),"second tab OTP");
   await wait(()=>otp!==null,"second OTP delivery");const next=otp;
   assert.notEqual(next,first);
   await p.ev(`{const i=document.querySelector('[data-otp-digit]');i.value=${JSON.stringify(first)};i.dispatchEvent(new Event('input',{bubbles:true}));true;}`);
   await p.click();
   await wait(()=>p.ev("document.body.innerText.includes('驗證碼錯誤或驗證已失效')"),"old shared challenge denied");
   const token=await p.ev("import('/js/devAuth.js').then(x=>x.getCsrf()).then(r=>r.json.requestToken)");
   const submit=page=>page.ev(`fetch('/api/auth/otp/verify',{
      method:'POST',headers:{'X-CSRF-TOKEN':${JSON.stringify(token)},'Content-Type':'application/json'},
      body:JSON.stringify({code:${JSON.stringify(next)}})
   }).then(r=>r.status)`);
   const results=await Promise.all([submit(p),submit(second)]);
   assert.equal(results.filter(status=>status===200).length,1);
   assert.ok(results.every(status=>[200,400,401,403].includes(status)));
   await p.nav("/admin");await p.expectRole("413570438","SYSTEM_ADMIN");
   await second.nav("/admin");await second.expectRole("413570438","SYSTEM_ADMIN");
   await p.logout("shared browser logout");
   assert.equal(await second.req("/api/auth/me"),401);
   await wait(()=>second.ev("!document.querySelector('.ia-user-name')"),"second tab Circuit revocation",72000);
   assert.ok(frames>0);assert.equal(leaks,0);
   console.log("PASS shared-context replacement, parallel OTP single success and second-tab logout/Circuit revocation");
   p.close();second.close();
 }else
 if(process.argv.includes("timed")){
   const newRolePage=await (await profile(17447))(), newOtpPage=await (await profile(17448))();
   await p.nav("/login"); await p.ready();
   await start("413570438"); await enterOtp(); await p.click(); await p.expectRole("413570438","SYSTEM_ADMIN");
   const sessionAt=Date.now();
   const sessionCookie=(await p.cmd("Network.getCookies",{urls:[base]})).cookies.find(c=>c.name==="__Host-ImagingAI.DevAuth");
   assert.ok(sessionCookie?.value);
   await newRolePage.nav("/login"); await newRolePage.ready();
   otp=null; await newRolePage.fill("413570452",pass); await newRolePage.click();
   await wait(()=>newRolePage.ev("document.querySelectorAll('[data-otp-digit]').length===6"),"timed role OTP stage");
   await wait(()=>otp!==null,"timed role code");
   await newRolePage.ev(`{const n=document.querySelector('[data-otp-digit]');n.value=${JSON.stringify(otp)};n.dispatchEvent(new Event('input',{bubbles:true}));true;}`);
   await newRolePage.click();
   await wait(()=>newRolePage.ev("document.body.innerText.includes('角色選擇剩餘')"),"timed role pending");
   const roleAt=Date.now();
   await newOtpPage.nav("/login"); await newOtpPage.ready();
   otp=null; await newOtpPage.fill("413570359",pass); await newOtpPage.click();
   await wait(()=>newOtpPage.ev("document.querySelectorAll('[data-otp-digit]').length===6"),"timed OTP pending");
   await wait(()=>otp!==null,"timed OTP code");
   const otpAt=Date.now(), expiredCode=otp;
   const rawPost=(page,operation,payload)=>page.ev(`import('/js/devAuth.js').then(async api=>{
     const csrf=await api.getCsrf();
     return fetch('/api/auth/'+${JSON.stringify(operation)},{
       method:'POST',headers:{'X-CSRF-TOKEN':csrf.json.requestToken,'Content-Type':'application/json'},
       body:JSON.stringify(${JSON.stringify(payload)})
     }).then(r=>r.status);
   })`);
   await Promise.all([
      (async()=>{await delay(Math.max(0,roleAt+120000-Date.now()));
         assert.equal(await rawPost(newRolePage,"select-role",{roleCode:"MEDICAL_REVIEWER"}),401);
         console.log("PASS Chromium role pending natural expiry 120s");})(),
      (async()=>{await delay(Math.max(0,otpAt+300000-Date.now()));
         assert.equal(await rawPost(newOtpPage,"otp/verify",{code:expiredCode}),401);
         console.log("PASS Chromium OTP natural expiry 300s");})(),
      (async()=>{for(const elapsed of [1200,1780]){
          await delay(Math.max(0,sessionAt+elapsed*1000-Date.now()));
          assert.equal(await apiStatus("/api/auth/me"),200);
          const current=(await p.cmd("Network.getCookies",{urls:[base]})).cookies.find(c=>c.name==="__Host-ImagingAI.DevAuth");
          assert.ok(current?.value===sessionCookie.value);
       }
       await delay(Math.max(0,sessionAt+1800000-Date.now()));
       await p.cmd("Network.setCookie",{name:sessionCookie.name,value:sessionCookie.value,url:base,secure:true,httpOnly:true,path:"/"});
       assert.equal(await apiStatus("/api/auth/me"),401);
       await wait(()=>p.ev("!document.querySelector('.ia-user-name')"),"expired Circuit revokes",72000);
       console.log("PASS Chromium Session natural expiry 30min, no renewal and old ticket refused");})()
   ]);
   p.close();newRolePage.close();newOtpPage.close();
 }else{
 step("OTP Chromium",p,"open login and validate gates","OTP stage before role or identity");
 await p.nav("/login");await p.ready();await start();
 assert.equal(await apiStatus("/api/auth/me"),401);
 assert.equal(await apiStatus("/api/auth/otp/verify"),404);
 assert.equal(await apiStatus("/api/auth/otp/resend","POST"),400);
 const pendingCookies=(await p.cmd("Network.getCookies",{urls:[base]})).cookies;
 const pendingCookie=pendingCookies.find(c=>c.name==="__Host-ImagingAI.DevOtp");
 assert.ok(pendingCookie?.secure && pendingCookie.httpOnly && pendingCookie.session && pendingCookie.sameSite==="Lax");
 assert.equal(await p.ev("import('/js/devAuth.js').then(x=>x.selectRole('SYSTEM_ADMIN')).then(r=>r.status)"),401);
 assert.equal(await apiStatus("/api/upload"),404);
 assert.equal(await apiStatus("/api/upload","POST"),404);
 assert.equal(await p.ev("!!document.querySelector('.ia-user-name')"),false);
 await p.click();
 await wait(()=>p.ev("document.body.innerText.includes('請確認輸入資料後再試')"),"empty OTP message");
 const wrong=otp==="000000"?"000001":"000000";
 await p.ev("let fields=document.querySelectorAll('[data-otp-digit]');fields[0].value="+JSON.stringify(wrong)+";fields[0].dispatchEvent(new Event('input',{bubbles:true}));true");
 await p.click();
 await wait(()=>p.ev("document.body.innerText.includes('驗證碼錯誤或驗證已失效')"),"wrong OTP message");
 await enterOtp();
 step("OTP Chromium",p,"verify then select reviewer","no identity before selection and trusted reviewer after selection");
 await p.click();
 await wait(()=>p.ev("document.body.innerText.includes('角色選擇剩餘')"),"role picker");
 assert.equal(await apiStatus("/api/auth/me"),401);
 await p.ev("Array.from(document.querySelectorAll('button')).find(b=>b.innerText.trim()==='醫療／資料審核人員').click();true");
 await p.expectRole("413570452","MEDICAL_REVIEWER");
 assert.equal(await apiStatus("/admin"),403);
 await p.logout("true logout");
 await start();
 step("OTP Chromium",p,"reload pending OTP","returns to credentials and consumes previous cookie");
 await p.nav("/login");await p.ready();
 assert.equal((await p.cmd("Network.getCookies",{urls:[base]})).cookies.some(c=>c.name==="__Host-ImagingAI.DevOtp"),false);
 await start();await enterOtp();await p.click();
 await wait(()=>p.ev("document.body.innerText.includes('角色選擇剩餘')"),"second role picker");
 await p.ev("Array.from(document.querySelectorAll('button')).find(b=>b.innerText.trim()==='系統管理／維護人員').click();true");
 await p.expectRole("413570452","SYSTEM_ADMIN");
 assert.equal(await apiStatus("/reviewer"),403);
 await p.logout("dual administrator logout");
 await start("413570438");
 await enterOtp();await p.click();
 await p.expectRole("413570438","SYSTEM_ADMIN");
 await p.logout("single administrator logout");
 const documentsAfterLogout=p.documents();
 await p.ev("history.back();true");
 await wait(()=>p.documents()>documentsAfterLogout,"browser back opens a fresh document");
 await p.ready();
 assert.equal(await apiStatus("/api/auth/me"),401);
 assert.equal(await p.ev("!!document.querySelector('.ia-user-name')"),false);
 console.log("PASS browser back after logout does not restore protected identity");
 assert.equal(await p.ev("JSON.stringify([Object.keys(localStorage),Object.keys(sessionStorage)])"),"[[],[]]");
 if(!process.argv.includes("quick")){
 step("OTP Chromium",p,"wait 60 real seconds before resend","disabled before the deadline, new OTP afterward");
 await start("413570359");
 await wait(()=>otp!==null,"first resend fixture delivery");
 const originalOtp=otp;
 const readSeconds=()=>p.ev("Number(document.body.innerText.match(/驗證碼剩餘 (\\d+) 秒/)?.[1])");
 const started=Date.now();
 assert.equal(await p.ev("Array.from(document.querySelectorAll('button')).find(x=>x.innerText.trim()==='重新發送').disabled"),true);
 assert.equal(await p.ev("import('/js/devAuth.js').then(async x=>{const csrf=await x.getCsrf();return fetch('/api/auth/otp/resend',{method:'POST',headers:{'X-CSRF-TOKEN':csrf.json.requestToken}}).then(r=>r.status)})"),429);
 await delay(60000);
 await wait(()=>p.ev("Array.from(document.querySelectorAll('button')).some(x=>x.innerText.trim()==='重新發送'&&!x.disabled)"),"resend unlocked");
 const remaining=await readSeconds();
 otp=null;
 await p.ev("Array.from(document.querySelectorAll('button')).find(x=>x.innerText.trim()==='重新發送').click();true");
 await wait(()=>otp!==null,"new code delivered");
 assert.ok(otp!==originalOtp);
 assert.ok((await readSeconds())<=remaining);
 const revised=otp;
 otp=originalOtp;await enterOtp();await p.click();
 await wait(()=>p.ev("document.body.innerText.includes('驗證碼錯誤或驗證已失效')"),"old OTP denied");
 otp=revised;await enterOtp();await p.click();await p.expectRole("413570359","MEDICAL_REVIEWER");
 await p.logout("resend login logout");
 console.log("PASS Chromium real 60s resend, old OTP refused and original deadline retained; elapsed "+(Date.now()-started)+" ms");
 }
 assert.ok(frames>0); assert.equal(leaks,0);
 console.log("PASS real Chromium HTTPS/YARP single and dual role OTP, reload cancellation, no SignalR disclosure, role boundaries and logout");
 p.close();
 }
 }
} catch(error) {
 console.error("FAIL browser "+JSON.stringify({step:activeStep,kind:error.constructor.name,source:String(error.stack).split("\n").filter(x=>x.includes("acceptance.mjs")).slice(0,3),actual:await activePage?.diagnose().catch(()=>null),transport:activePage?.transport()}));
 process.exitCode=1;
} finally {
 lineReader.close();process.stdin.pause();
 for(const profile of profiles){profile.stopping=true;profile.observer?.close();const {proc,dir}=profile;proc.kill();await new Promise(r=>{if(proc.exitCode!==null || proc.signalCode!==null)r();else proc.once("exit",r)});await rm(dir,{recursive:true,force:true,maxRetries:4,retryDelay:250});}
}









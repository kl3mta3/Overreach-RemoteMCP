'use strict';
const $ = id => document.getElementById(id);
let connectionId = '', credentials = null;
function message(text) { $('message').textContent = text; }
function stage(name) {
  ['identify','authorize','connected'].forEach(id => $(id).hidden = id !== name);
  ['identify','authorize','connected'].forEach((id,i) => $('step'+(i+1)).classList.toggle('active', id === name));
}
async function post(path, data) {
  const response = await fetch(path, {method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify(data),cache:'no-store',credentials:'omit'});
  const result = await response.json();
  if (!response.ok) throw new Error(result.error || 'Could not complete the request.');
  return result;
}
function download(name, blob) {
  const url = URL.createObjectURL(blob), link = document.createElement('a');
  link.href = url; link.download = name; link.click(); setTimeout(() => URL.revokeObjectURL(url), 1000);
}
async function copy(text) { await navigator.clipboard.writeText(text); message('Copied. Keep private credentials out of chat and shared documents.'); }
function bundle() { return JSON.stringify({connectionId:credentials.id,transport:'streamable-http',url:credentials.endpoint,headers:{Authorization:'Bearer '+credentials.token},certificateSha256:credentials.fingerprint},null,2); }
function handler(id, event, action) {
  $(id).addEventListener(event, async e => {
    e.preventDefault(); message('');
    const button = e.currentTarget.tagName === 'FORM' ? e.currentTarget.querySelector('button') : e.currentTarget;
    button.disabled = true;
    try { await action(); } catch (err) { message(err.message || 'Request failed.'); } finally { button.disabled = false; }
  });
}
handler('identifyForm','submit',async () => {
  connectionId = $('connectionId').value.trim().toLowerCase();
  await post('/pair/identify',{id:connectionId});
  $('chosenId').textContent = connectionId; stage('authorize'); $('code').focus();
});
handler('back','click',() => { $('code').value=''; stage('identify'); });
handler('authorizeForm','submit',async () => {
  credentials = await post('/pair/redeem',{id:connectionId,code:$('code').value.trim()});
  $('code').value = '';
  $('fingerprint').textContent = credentials.fingerprint.match(/.{1,4}/g).join(' ');
  $('endpoint').textContent = credentials.endpoint;
  $('header').textContent = 'Authorization: Bearer '+credentials.token;
  stage('connected');
});
handler('downloadCert','click',() => download('server.cer',new Blob([Uint8Array.from(atob(credentials.certificate),c=>c.charCodeAt(0))],{type:'application/pkix-cert'})));
handler('downloadPem','click',() => download('server.pem',new Blob(['-----BEGIN CERTIFICATE-----\n'+credentials.certificate.match(/.{1,64}/g).join('\n')+'\n-----END CERTIFICATE-----\n'],{type:'application/x-pem-file'})));
handler('checkCert','click',async () => {
  const response = await fetch('/connect/check',{cache:'no-store',credentials:'omit'});
  if (!response.ok) throw new Error('HTTPS check failed.');
  $('certResult').textContent = (await response.json()).message;
  $('credentials').hidden = false;
});
handler('copyUrl','click',() => copy(credentials.endpoint));
handler('copyHeader','click',() => copy('Authorization: Bearer '+credentials.token));
handler('copyBundle','click',() => copy(bundle()));
handler('saveBundle','click',() => download(credentials.id+'-connection.json',new Blob([bundle()],{type:'application/json'})));
handler('clear','click',() => { credentials=null; $('header').textContent=''; $('endpoint').textContent=''; $('credentials').hidden=true; stage('identify'); message('Credentials cleared. To obtain a new token, generate a new authorization code in the server app.'); });
window.addEventListener('pagehide',() => { credentials=null; $('header').textContent=''; });

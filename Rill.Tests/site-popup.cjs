// Run the production popup without real host grants. Browser approval is simulated.
const vm = require('node:vm');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const source = fs.readFileSync('browser/popup.js', 'utf8');
async function check(url,expected,incognito=false) {
  const elements = {}, requests = [], actions = [];
  let consent = false;
  const row = () => ({ setAttribute() {}, append() {}, replaceChildren() {}, hidden:true, textContent:'' });
  const document = { createElement: row, getElementById: id => elements[id] ||= row() };
  const api = {
    tabs:{ query: async () => [{id:3,url,incognito}], sendMessage:async () => {} },
    permissions:{request:async ({origins}) => {requests.push([...origins]); return consent;}},
    runtime:{ getManifest:()=>({incognito:'spanning'}), sendMessage: async msg => {
      actions.push(msg.action);
      if (msg.action === 'show') return {active:true};
      if (msg.action === 'enableSite') {
        assert.equal(msg.pattern, expected);
        return { matches:[expected] };
      }
      return { matches:[] };
    }}
  };
  vm.runInNewContext(source, {chrome:api, document, URL});
  await new Promise(r => setImmediate(r));
  assert.equal(requests.length,0);
  if (incognito) {
    assert.deepEqual(actions,['show']);
    assert.equal(elements.accessList.hidden,true);
    assert.match(elements.explain.textContent,/Private window/);
    assert.equal(elements.hostname,undefined);
    return;
  }
  if (!expected) {
    assert.equal(elements.current?.hidden ?? true,true);
    return;
  }
  assert.equal(elements.hostname.textContent, new URL(expected).hostname);
  await elements.always.onclick();
  assert.deepEqual(requests,[[expected]]);
  assert.match(elements.error.textContent,/declined/);
  assert.equal(actions.includes('enableSite'),false);
  consent=true;
  await elements.always.onclick();
  assert.deepEqual(requests,[[expected],[expected]]);
  assert.equal(elements.always.textContent,'Remove automatic access');
  await elements.always.onclick();
  assert.equal(requests.length,2);
  assert.equal(elements.always.textContent,'Always show here');
  assert.deepEqual(actions,['sites','show','enableSite','disableSite']);
}
(async()=>{
  await check('https://session.example.com/path?secret=keep-out',null,true);
  await check('https://movies.example.com:8443/path?secret=123#foo','https://movies.example.com/*');
  await check('https://ab-c.example.com/watch','https://ab-c.example.com/*');
  for(const url of ['http://movies.example.com/','https://user:pass@site.example.com/', 'file:///C:/a', 'about:addons','https://*.example.com/'])
    await check(url,null);
  console.log('PASS  explicit single HTTPS hostname, no path or tokens, denial, grant and revoke, unsafe origins excluded');
})().catch(e=>{console.error(e);process.exitCode=1});

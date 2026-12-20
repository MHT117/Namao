const vm = require('node:vm');
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const gecko = process.argv.includes('--zen');
const dir = path.resolve(process.env.NAMAO_BROWSER_BUILD || path.join(__dirname,'..','dist','Namao'), gecko ? 'zen' : 'browser');
const manifest = require(path.join(dir, 'manifest.json'));
const extId = gecko ? manifest.browser_specific_settings.gecko.id : crypto.createHash('sha256').update(Buffer.from(manifest.key, 'base64')).digest('hex')
  .slice(0, 32).replace(/./g, c => String.fromCharCode(97 + parseInt(c, 16)));
assert.ok(fs.readFileSync(path.join(__dirname, '..', 'Rill/BrowserHost.cs'), 'utf8').includes(extId));
assert.equal(gecko ? manifest.background.scripts[0] : manifest.background.service_worker, 'worker.js');
assert.deepEqual(manifest.permissions.slice().sort(), ['activeTab', 'contextMenus', 'nativeMessaging', 'scripting', 'storage']);
const ytPattern = 'https://www.youtube.com/*';
assert.deepEqual(manifest.host_permissions,[ytPattern]);
assert.deepEqual(manifest.optional_host_permissions,['https://*/*']);
for (const key of ['content_scripts', 'optional_permissions', 'externally_connectable'])
  assert.equal(manifest[key], undefined);
assert.equal(manifest.incognito, gecko ? 'spanning' : 'not_allowed');
assert.match(manifest.content_security_policy.extension_pages, /connect-src 'none'/);
console.log('PASS  native identity, only YouTube required, no automatic scripts or network access for extension pages');

function event() { return { addListener(fn) { this.fire = fn; } }; }
const page = { id: 8, incognito: false, url: 'https://example.org/watch' };
const sender = { id: extId, tab: page, url: page.url };
const popup = { id: extId, url: 'extension://rill/popup.html' };
let native = [], injected = [], menus = [], failFrames = false, failPort = false;
const origins = new Set([ytPattern]);
let scripts = [], settings = {};
const api = {
  permissions: {
    getAll: async () => ({ origins: [...origins] }),
    remove: async ({ origins: [origin] }) => origins.delete(origin),
    onAdded: event(), onRemoved: event()
  },
  storage: { local: {
    get: async defaults => ({ ...defaults, ...settings }),
    set: async data => Object.assign(settings, data)
  } },
  runtime: {
    id: extId, getURL: file => 'extension://rill/' + file, getManifest: () => manifest,
    onInstalled: event(), onStartup: event(), onMessage: event(),
    connectNative(host) {
      assert.equal(host, 'app.rill.downloads');
      return {
        onMessage: event(), onDisconnect: event(),
        postMessage(message) {
          native.push(JSON.parse(JSON.stringify(message)));
          if (failPort) this.onDisconnect.fire();
          else this.onMessage.fire({ accepted: true });
        }, disconnect() {}
      };
    }
  },
  scripting: {
    getRegisteredContentScripts: async () => scripts,
    registerContentScripts: async values => { assert.equal(scripts.length,0); scripts = JSON.parse(JSON.stringify(values)); },
    updateContentScripts: async values => { assert.equal(scripts[0].id, values[0].id); scripts = JSON.parse(JSON.stringify(values)); },
    unregisterContentScripts: async ({ ids }) => { assert.equal(ids[0], scripts[0].id); scripts = []; },
    executeScript: async ({target, files}) => {
    assert.equal(files.join(), 'video.js');
    injected.push({ ...target });
    if (failFrames && target.allFrames) throw new Error('cross-origin frame');
    return [{ frameId: 0, result: { active: true, found: true } }];
  } },
  tabs: { query: async () => [page] },
  commands: { onCommand: event() },
  contextMenus: { onClicked: event(), async removeAll() {}, create(item) { menus.push(item.id); } },
  action: { setBadgeText() {} }
};
vm.runInNewContext(fs.readFileSync(path.join(dir, 'worker.js'), 'utf8'), { [gecko ? 'browser' : 'chrome']: api, URL, TextEncoder });
const post = (msg, from = sender) => new Promise(resolve => {
  if (!api.runtime.onMessage.fire(msg, from, resolve)) resolve(null);
});
(async () => {
  await api.runtime.onInstalled.fire();
  assert.ok(menus.includes('rill-show'));
  assert.deepEqual(scripts[0].matches, [ytPattern]);
  assert.equal(scripts[0].persistAcrossSessions,true);
  assert.deepEqual(scripts[0].js,['video.js']);
  const other = 'https://example.org/*';
  const request = {action:'enableSite', pattern: other, tabId:page.id};
  assert.equal(await post(request),null);
  assert.ok((await post(request,popup)).error);
  for (const pattern of ['<all_urls>','http://example.org/*','https://*/*','https://*.example.org/*','https://example.org/bad','https://x@y.com/*']) {
    assert.ok((await post({...request,pattern},popup)).error);
    origins.add(pattern);
  }
  await api.permissions.onAdded.fire();
  assert.deepEqual(scripts[0].matches,[ytPattern]);
  origins.add(other);
  await api.permissions.onAdded.fire();
  assert.deepEqual(scripts[0].matches,[other,ytPattern]);
  assert.equal((await post({action:'checkAuto'})).active,true);
  assert.equal((await post({action:'checkAuto'},{...sender,url:'https://other.example.org/'})).active,false);
  await post({action:'disableSite',pattern:ytPattern},popup);
  await api.runtime.onStartup.fire();
  assert.deepEqual(scripts[0].matches,[other]);
  await post({action:'disableSite',pattern:other},popup);
  assert.ok(!origins.has(other));
  assert.equal(scripts.length,0);
  page.url = 'https://www.youtube.com/';
  await post({...request,pattern:ytPattern},popup);
  page.url = sender.url;
  assert.deepEqual(scripts[0].matches,[ytPattern]);
  origins.add(other);
  await api.permissions.onAdded.fire();
  origins.delete(other);
  await api.permissions.onRemoved.fire();
  assert.deepEqual(scripts[0].matches,[ytPattern]);
  assert.deepEqual(native,[]);
  console.log('PASS  exact hosts only, no subdomains, pause persists, browser and popup revocations both unregister');
  assert.deepEqual(injected, []);
  for (const from of [sender, { ...sender, id: 'unrelated' }, { ...popup, tab: {incognito: true} }]) {
    assert.equal(await post({ action: 'show', tabId: 8 }, from), null);
    assert.equal(await post({ action: 'links', urls: [page.url] }, from), null);
  }
  await post({ action: 'show', tabId: 7 }, popup);
  for (const tab of [{ ...page, incognito: undefined }, { ...page, url: 'file:///local' }, { ...page, url: 'about:config' }])
    await api.commands.onCommand.fire('show-video', tab);
  assert.deepEqual(injected, []);
  assert.equal((await post({ action: 'show', tabId: 8 }, popup)).active, true);
  failFrames = true;
  await api.commands.onCommand.fire('show-video', page);
  assert.deepEqual(injected, [true, true, false].map(allFrames => ({tabId: 8, allFrames})));
  assert.deepEqual(native, []);
  console.log('PASS  only explicit activation on a web tab, main-frame fallback, zero native messages during detection');
  for (const url of ['javascript:1','blob:abc','file:///test','https://login:x@example.org','https://example.org\nfoo', null, 123]) {
    assert.equal((await post({video:true,urls:[url]})).accepted, false);
  }
  const yt = 'https://www.youtube.com/watch?v=aqz-KE-bpKQ';
  const video = { video: true, urls: [yt] };
  for (const from of [{ ...sender, id: 'unrelated' }, { ...sender, tab: {incognito: true} }, popup])
    assert.equal(await post(video, from), null);
  assert.equal(await post({ ...video, urls: [yt, yt] }), null);
  assert.equal(await post({ ...video, listQualities: true }), null);
  const ytSender = { ...sender, url: yt + '&list=xyz' };
  assert.equal(await post({ ...video, listQualities: true, urls: [yt + '&list=xyz'] }, ytSender), null);
  assert.equal(await post({ ...video, format: '--invalid' }, ytSender), null);
  assert.deepEqual(native, []);
  await post({ ...video, listQualities: true, cookies: 'ignore', title: 'ignore', capture: true }, ytSender);
  assert.deepEqual(native.pop(), {urls:[yt], capture:false, video:true, listQualities:true});
  await post({ ...video, format: '137+140' }, ytSender);
  assert.deepEqual(native.pop(), {urls:[yt], capture:false, video:true, format:'137+140'});
  await post({ video:true, urls:['https://example.org/movie?token=a%2Bb#private'] });
  assert.deepEqual(native.pop(), { video:true, capture:false, urls:['https://example.org/movie?token=a%2Bb'] });
  await post({ action:'links', tabId:7, urls:[page.url] }, popup);
  assert.deepEqual(native, []);
  await post({ action:'links', tabId:8, urls:[page.url, yt] }, popup);
  assert.deepEqual(native.pop(), {urls:[page.url,yt], video:false, capture:false});
  await api.contextMenus.onClicked.fire({menuItemId:'rill-link',linkUrl:page.url},page);
  assert.deepEqual(native.pop(), {urls:[page.url],video:false,capture:false});
  page.incognito = true;
  const initial = JSON.stringify(settings);
  injected = [];
  await api.commands.onCommand.fire('show-video', page);
  assert.equal(injected.length, gecko ? 2 : 0);
  assert.ok((await post(request,popup)).error);
  assert.ok((await post({action:'disableSite',pattern:ytPattern},popup)).error);
  assert.equal(JSON.stringify(settings),initial);
  assert.deepEqual(native, []);
  await post({...video, listQualities:true, private:false},ytSender);
  await post({...video, format:'137+140'},ytSender);
  await post({action:'links', tabId:8, urls:[page.url]},popup);
  await api.contextMenus.onClicked.fire({menuItemId:'rill-link',linkUrl:page.url},page);
  assert.deepEqual(native,gecko ? [
    {privateUrls:[yt], video:true, capture:false, listQualities:true},
    {privateUrls:[yt], video:true, capture:false, format:'137+140'},
    {privateUrls:[page.url], video:false, capture:false},
    {privateUrls:[page.url], video:false, capture:false}
  ] : []);
  console.log('PASS  private access restricted to Zen, no site changes, private links never in legacy messages');
  page.incognito = false;
  failPort = true;
  assert.equal((await post(video, ytSender)).accepted, false);
  console.log('PASS  rejected unauthorized messages and invalid links, selected data only, native failure handled');
})().catch(error => { console.error(error); process.exitCode = 1; });

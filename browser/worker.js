'use strict';

const host = 'app.rill.downloads';
const api = globalThis.browser || chrome;
const popup = api.runtime.getURL('popup.html');
const zenPrivate = api.runtime.id === 'rill-downloads@rill.local' && api.runtime.getManifest().incognito === 'spanning';

function supported(tab) {
  return Number.isInteger(tab?.id) && (tab.incognito === false || (zenPrivate && tab.incognito === true));
}

function cleanLink(value) {
  if (typeof value !== 'string' || value.length > 32768 || /[\u0000-\u001f\u007f]/.test(value)) return null;
  try {
    const url = new URL(value);
    if (!/^https?:$/.test(url.protocol) || url.username || url.password) return null;
    // Fragments may carry private state and are never part of an HTTP request.
    url.hash = '';
    return url.href;
  } catch { return null; }
}

// Optional host declarations only make requests possible. Register a script
// for exact grants only. In particular, never copy a browser wildcard into matches.
const youtube = 'https://www.youtube.com/*';
const autoId = 'namao-approved-video';

function sitePattern(value) {
  if (!cleanLink(value)) return null;
  const url = new URL(value);
  if (url.protocol !== 'https:' || !/^[a-z0-9.-]+$/i.test(url.hostname) || url.hostname.endsWith('.')) return null;
  return 'https://' + url.hostname + '/*';
}

async function reconcile(change) {
  const granted = (await api.permissions.getAll()).origins || [];
  const exact = new Set(granted.filter(pattern => sitePattern(pattern) === pattern));
  const prefs = await api.storage.local.get({ youtubePaused: false, autoHosts: [] });
  if (change?.youtubePaused !== undefined) prefs.youtubePaused = change.youtubePaused;
  if (prefs.youtubePaused) exact.delete(youtube);
  const matches = [...exact].sort();
  const [old] = await api.scripting.getRegisteredContentScripts({ ids: [autoId] });
  // Unregistering alone only affects new documents. Open pages listen for this change.
  if (change || JSON.stringify(prefs.autoHosts) !== JSON.stringify(matches))
    await api.storage.local.set({ youtubePaused: prefs.youtubePaused, autoHosts: matches });
  if (matches.length === 0) {
    if (old) await api.scripting.unregisterContentScripts({ ids: [autoId] });
  } else {
    const script = { id: autoId, js: ['video.js'], matches, runAt: 'document_idle',
      allFrames: true, persistAcrossSessions: true };
    if (!old) await api.scripting.registerContentScripts([script]);
    else if (JSON.stringify([...old.matches].sort()) !== JSON.stringify(matches))
      await api.scripting.updateContentScripts([script]);
  }
  return { matches, youtubePaused: prefs.youtubePaused };
}

// Serialize browser startup, permission events and popup actions.
let registrations = Promise.resolve();
function refreshSites(change) {
  const next = registrations.then(() => reconcile(change));
  registrations = next.catch(() => {});
  return next;
}

async function manageSite(request) {
  const [tab] = await api.tabs.query({ active: true, currentWindow: true });
  if (tab?.incognito !== false) return { error: 'Manage sites in a regular window.' };
  if (request.action === 'sites') return refreshSites();
  const pattern = request.pattern;
  if (!pattern || sitePattern(pattern) !== pattern) return { error: 'Invalid website.' };
  if (request.action === 'disableSite') {
    if (pattern === youtube) return refreshSites({ youtubePaused: true });
    await api.permissions.remove({ origins: [pattern] });
    const state = await refreshSites();
    return state.matches.includes(pattern) ? { error: 'Check this site in your browser’s extension settings.' } : state;
  }
  if (tab.id !== request.tabId || sitePattern(tab.url) !== pattern)
    return { error: 'Reopen Namao on the selected page.' };
  const state = await refreshSites(pattern === youtube ? { youtubePaused: false } : undefined);
  return state.matches.includes(pattern) ? state : { error: 'This site has not been granted access.' };
}

api.runtime.onStartup.addListener(() => refreshSites());
api.permissions.onAdded.addListener(() => refreshSites());
api.permissions.onRemoved.addListener(() => refreshSites());

async function badge(tabId, error = false) {
  if (!Number.isInteger(tabId)) return;
  try {
    await api.action.setBadgeText({ tabId, text: error ? '!' : '' });
  } catch { /* The originating tab may have closed. */ }
}

async function showVideo(tab) {
  if (!supported(tab) || !cleanLink(tab.url))
    return { error: 'Open Namao on a supported HTTP or HTTPS page.' };
  const tabId = tab.id;
  try {
    // activeTab authorizes the selected site only. Some browsers reject the
    // entire frame set if it contains a player from a different origin.
    const inject = allFrames => api.scripting.executeScript({ target: { tabId, allFrames }, files: ['video.js'] });
    const results = await inject(true).catch(() => inject(false));
    if (!results.some(r => r.frameId === 0 && r.result?.active)) throw new Error();
    await badge(tabId);
    return { active: true, found: results.some(r => r.result?.found) };
  } catch {
    await badge(tabId, true);
    return { error: 'Namao could not start on this page. Try opening the video in its own tab.' };
  }
}

async function send(tab, values, video = false, options = {}) {
  try {
    if (!supported(tab)) throw new Error('Reopen Namao on the selected tab.');
    if (!Array.isArray(values) || !values.length || values.length > (video ? 1 : 1000))
      throw new Error('Select valid links first.');
    const urls = values.map(cleanLink);
    if (urls.some(url => !url)) throw new Error('Choose HTTP or HTTPS links without embedded credentials.');
    // Use the browser's tab flag only. An older host must reject a private
    // request instead of treating its URLs as a regular download.
    const message = { [tab.incognito ? 'privateUrls' : 'urls']: urls, video, capture: false, ...options };
    if (new TextEncoder().encode(JSON.stringify(message)).length > 1024 * 1024)
      throw new Error('Too many links. Select fewer items.');
    const reply = await new Promise((resolve, reject) => {
      const port = api.runtime.connectNative(host);
      port.onDisconnect.addListener(() => {
        void api.runtime.lastError;
        reject(new Error('Check the browser connection in Namao settings.'));
      });
      port.onMessage.addListener(result => {
        resolve(result);
        port.disconnect();
      });
      port.postMessage(message);
    });
    if (reply.error) return { accepted: false, error: 'Namao could not process this link. Check the source and try again.' };
    return { accepted: reply.accepted === true, choices: reply.choices };
  } catch (e) {
    return { accepted: false, error: e.message };
  }
}

api.runtime.onInstalled.addListener(async () => {
  await refreshSites().catch(() => {});
  await api.contextMenus.removeAll();
  api.contextMenus.create({ id: 'rill-show', title: 'Show Namao video controls', contexts: ['page', 'video'] });
  api.contextMenus.create({ id: 'rill-link', title: 'Download link with Namao', contexts: ['link'] });
  api.contextMenus.create({ id: 'rill-media', title: 'Download media with Namao', contexts: ['audio', 'video', 'image'] });
});

api.commands.onCommand.addListener(async (name, tab) => {
  if (name !== 'show-video') return;
  await showVideo(tab || (await api.tabs.query({ active: true, currentWindow: true }))[0]);
});

api.contextMenus.onClicked.addListener(async (info, tab) => {
  if (!supported(tab)) return;
  if (info.menuItemId === 'rill-show') return showVideo(tab);
  if (!['rill-link', 'rill-media'].includes(info.menuItemId)) return;
  const url = info.menuItemId === 'rill-link' ? info.linkUrl : info.srcUrl;
  const result = await send(tab, [url], info.menuItemId === 'rill-media' && info.mediaType === 'video');
  await badge(tab.id, !!result.error);
});

api.runtime.onMessage.addListener((request, sender, reply) => {
  if (!request || sender.id !== api.runtime.id) return false;
  if (sender.url === popup) {
    if (sender.tab) return false;
    if (['sites', 'enableSite', 'disableSite'].includes(request.action)) {
      manageSite(request).then(reply, () => reply({ error: 'Could not update site access. Reopen Namao and try again.' }));
    } else if (request.action === 'show') {
      api.tabs.query({ active: true, currentWindow: true }).then(([tab]) =>
        tab && tab.id === request.tabId ? showVideo(tab) : { error: 'Reopen Namao on the selected tab.' }
      ).then(reply, () => reply({ error: 'Could not get the active tab.' }));
    } else if (request.action === 'links') {
      api.tabs.query({ active: true, currentWindow: true }).then(([tab]) =>
        supported(tab) && tab.id === request.tabId ? send(tab, request.urls) : { error: 'Reopen Namao on the selected tab.' }
      ).then(reply, () => reply({ error: 'Could not get the active tab.' }));
    } else return false;
    return true;
  }
  if (!supported(sender.tab)) return false;
  if (request.action === 'checkAuto' && cleanLink(sender.url)) {
    const pattern = sitePattern(sender.url);
    refreshSites().then(state => reply({ active: state.matches.includes(pattern) }), () => reply({ active: false }));
    return true;
  }
  // Only the isolated video script may request a single video. No forwarding
  // arbitrary fields, page contents, titles, cookies, or tab information.
  if (!sender.tab || !cleanLink(sender.url) || request.video !== true ||
      !Array.isArray(request.urls) || request.urls.length !== 1) return false;
  const options = {};
  if (request.listQualities || request.format != null) {
    if (!/^(?:(?:www|m|music)\.)?youtube\.com$|^(?:www\.)?youtube-nocookie\.com$/.test(new URL(sender.url).hostname) ||
        typeof request.urls[0] !== 'string' || !/^https:\/\/www\.youtube\.com\/watch\?v=[\w-]{11}$/.test(request.urls[0]))
      return false;
    if (request.listQualities === true && request.format == null) options.listQualities = true;
    else if (!request.listQualities && typeof request.format === 'string' &&
             /^\d[\w-]{0,48}(\+\d[\w-]{0,48})?$/.test(request.format)) options.format = request.format;
    else return false;
  }
  send(sender.tab, request.urls, true, options).then(reply);
  return true;
});

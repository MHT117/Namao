const api = globalThis.browser || chrome;
const get = id => document.getElementById(id);
const selected = new Set();
let urls = [], visible = [], tabId, running = false;

function update() {
  get('all').checked = visible.length > 0 && visible.every(u => selected.has(u));
  get('send').disabled = !selected.size;
  get('send').textContent = selected.size ? 'Send to Namao (' + selected.size + ')' : 'Send to Namao';
}

function render() {
  visible = urls.filter(url => url.toLowerCase().includes(get('search').value.toLowerCase()));
  get('links').replaceChildren();
  if (!visible.length) get('links').textContent = 'No matching HTTP or HTTPS links.';
  for (const url of visible) {
    const label = document.createElement('label');
    const check = document.createElement('input');
    const text = document.createElement('span');
    check.type = 'checkbox';
    check.checked = selected.has(url);
    check.onchange = () => {
      check.checked ? selected.add(url) : selected.delete(url);
      update();
    };
    const parsed = new URL(url);
    text.textContent = (parsed.pathname.split('/').pop() || '/') + '  ·  ' + parsed.host;
    label.title = parsed.origin + parsed.pathname;
    label.append(check, text);
    get('links').append(label);
  }
  update();
}

get('all').onchange = e => {
  for (const url of visible) e.target.checked ? selected.add(url) : selected.delete(url);
  render();
};
get('search').oninput = render;
get('send').onclick = () => {
  api.runtime.sendMessage({ action: 'links', tabId, urls: [...selected] });
  window.close();
};

async function toggleVideo() {
  const toggle = get('videoButton');
  toggle.disabled = true;
  get('error').textContent = '';
  try {
    if (running) {
      await api.tabs.sendMessage(tabId, { action: 'stop' });
      running = false;
      get('status').textContent = 'Video detection stopped';
    } else {
      const result = await api.runtime.sendMessage({ action: 'show', tabId });
      running = !!result?.active;
      get('status').textContent = running
        ? (result.found ? 'Video controls are on for this page' : 'Ready when a video plays on this page')
        : 'Video detection unavailable';
      get('error').textContent = result?.error || '';
    }
    get('hint').hidden = !running;
  } catch {
    get('error').textContent = 'The page changed. Reopen Namao on the video tab.';
  } finally {
    toggle.textContent = running ? 'Stop on this page' : 'Show video controls';
    toggle.disabled = false;
  }
}
get('videoButton').onclick = toggleVideo;

// Link enumeration is a separate, explicit action. Keep the list in this popup only.
get('find').onclick = async () => {
  try {
    const [result] = await api.scripting.executeScript({
      target: { tabId },
      func: () => {
        const links = new Set();
        for (const el of document.querySelectorAll('a[href],video,audio,source[src],img[src]')) {
          const url = el.href || el.currentSrc || el.src;
          if (typeof url !== 'string' || !/^https?:\/\//i.test(url)) continue;
          try {
            const parsed = new URL(url);
            if (parsed.username || parsed.password) continue;
            parsed.hash = '';
            links.add(parsed.href);
          } catch { continue; }
          if (links.size >= 1000) break;
        }
        return [...links];
      }
    });
    urls = result.result;
    selected.clear();
    get('results').hidden = false;
    render();
  } catch {
    get('error').textContent = 'Open a regular web page to find direct links.';
  }
};

const youtube = 'https://www.youtube.com/*';
let pattern, automatic = false;

function displaySites(state) {
  if (state?.error || !Array.isArray(state?.matches)) throw new Error(state?.error || 'Cannot load site settings.');
  automatic = !!pattern && state.matches.includes(pattern);
  const button = get('always');
  button.disabled = !pattern;
  button.setAttribute('aria-pressed', String(automatic));
  button.textContent = automatic ? (pattern === youtube ? 'Pause automatic controls' : 'Remove automatic access')
    : 'Always show here';
  if (pattern) {
    get('current').hidden = false;
    get('hostname').textContent = new URL(pattern).hostname;
    get('explain').textContent = pattern === youtube
      ? (automatic ? 'Automatic on YouTube. Pausing stops detection but keeps the YouTube permission.'
        : 'Automatic detection is paused. The YouTube permission is still installed.')
      : (automatic ? 'Automatic on this HTTPS hostname only. Remove access to return to manual controls.'
        : 'Allow access to pages on this HTTPS hostname only. Other subdomains stay separate.');
  }
  get('siteCount').textContent = 'Automatic sites (' + state.matches.length + ')';
  const list = get('sites');
  list.replaceChildren();
  for (const item of state.matches) {
    const row = document.createElement('div');
    row.className = 'site';
    const name = document.createElement('span');
    name.dir = 'ltr';
    name.textContent = new URL(item).hostname;
    const remove = document.createElement('button');
    remove.textContent = item === youtube ? 'Pause' : 'Remove';
    remove.setAttribute('aria-label', remove.textContent + ' ' + name.textContent);
    remove.onclick = () => changeSite(item, false);
    row.append(name, remove);
    list.append(row);
  }
  if (!state.matches.length) list.textContent = 'No sites enabled.';
}

async function changeSite(site, enable) {
  get('error').textContent = '';
  get('always').disabled = true;
  try {
    if (enable) {
      if (!site || site !== pattern || site.includes('*.', 0) || site.includes('://*')) return;
      // Call synchronously inside the click gesture, with only the active hostname.
      if (!await api.permissions.request({ origins: [site] })) {
        get('error').textContent = 'Access was declined. You can still use the shortcut.';
        return;
      }
    }
    const state = await api.runtime.sendMessage({ action: enable ? 'enableSite' : 'disableSite', pattern: site, tabId });
    displaySites(state);
    if (site === pattern && !enable) {
      await api.tabs.sendMessage(tabId, { action: 'stop' }).catch(() => {});
      running = false;
      get('videoButton').textContent = 'Show video controls';
      get('hint').hidden = true;
      get('status').textContent = 'Automatic detection off';
    }
    if (site === pattern && enable && !running) await toggleVideo();
  } catch (e) {
    get('error').textContent = e.message || 'Could not change site access.';
  } finally {
    get('always').disabled = !pattern;
  }
}
get('always').onclick = () => changeSite(pattern, !automatic);

async function init() {
  const [tab] = await api.tabs.query({ active: true, currentWindow: true });
  if (tab?.incognito) {
    get('accessList').hidden = true;
    get('explain').textContent = 'Private window · Change automatic sites in a regular window. Selected links stay in Namao until removal or exit. Saved files remain.';
    if (api.runtime.getManifest().incognito !== 'spanning' || !Number.isInteger(tab.id) || !/^https?:\/\//i.test(tab.url || '')) {
      get('status').textContent = 'Unavailable on this page';
      get('hint').hidden = true;
      return;
    }
    tabId = tab.id;
    get('find').disabled = false;
    await toggleVideo();
    return;
  }
  const state = api.runtime.sendMessage({ action: 'sites' });
  if (!Number.isInteger(tab?.id) || !/^https?:\/\//i.test(tab.url || '')) {
    get('status').textContent = 'Open Namao on a regular web page';
    get('hint').hidden = true;
    displaySites(await state);
    return;
  }
  const url = new URL(tab.url);
  if (url.protocol === 'https:' && !url.username && !url.password &&
      /^[a-z0-9.-]+$/i.test(url.hostname) && !url.hostname.endsWith('.'))
    pattern = 'https://' + url.hostname + '/*';
  tabId = tab.id;
  get('find').disabled = false;
  await toggleVideo();
  displaySites(await state);
}

init().catch(() => { get('error').textContent = 'Could not load site access. Reopen Namao.'; });

(() => {
  'use strict';
  const api = globalThis.browser || chrome;
  if (!/^https?:$/.test(location.protocol)) return;
  if (api.extension?.inIncognitoContext && api.runtime.getManifest().incognito !== 'spanning') return;
  try { if (window.top.location.origin !== location.origin) return; }
  catch { return; }
  // Isolated-world state, never exposed through the page's window or messages.
  if (globalThis.rillVideoControls) return globalThis.rillVideoControls.show();
  const lifetime = new AbortController();
  const { signal } = lifetime;

  // Runs in the extension's isolated world, separately in every permitted frame.
  const overlays = new Map();
  const watched = new WeakSet();
  let dismissed = new WeakMap();
  const encrypted = new WeakSet();
  const visibility = new IntersectionObserver(changes => {
    for (const change of changes) {
      const entry = overlays.get(change.target);
      if (entry) entry.visible = change.isIntersecting;
    }
    schedule();
  });
  let timer = 0, frame = 0;

  function direct(value) {
    try {
      const url = new URL(value);
      if (!/^https?:$/.test(url.protocol) || url.username || url.password) return '';
      url.hash = '';
      return url.href;
    } catch { return ''; }
  }

  function youtubeUrl(video) {
    if (!/^(?:(?:www|m|music)\.)?youtube\.com$|^(?:www\.)?youtube-nocookie\.com$/.test(location.hostname)) return '';
    if (video.closest('ytd-video-preview, ytd-moving-thumbnail-renderer, .ad-showing, .ad-interrupting')) return '';
    const path = location.pathname.split('/').filter(Boolean);
    const id = path[0] === 'watch' ? new URLSearchParams(location.search).get('v')
      : ['shorts', 'embed', 'live', 'v'].includes(path[0]) ? path[1] : '';
    return /^[\w-]{11}$/.test(id || '') ? 'https://www.youtube.com/watch?v=' + id : '';
  }

  function playbackUrl(video) {
    // YouTube reuses players for previews, ads, shorts and same-document navigation.
    if (location.hostname === 'www.youtube.com') return youtubeUrl(video);
    return video.currentSrc || (video.hasAttribute('src') ? video.src : '');
  }

  function remove(video) {
    const entry = overlays.get(video);
    if (!entry) return;
    clearTimeout(entry.timeout);
    clearTimeout(entry.fade);
    visibility.unobserve(video);
    entry.host.remove();
    overlays.delete(video);
    if (!overlays.size) {
      clearInterval(timer);
      timer = 0;
    }
  }

  function position(video, entry) {
    if (!api.runtime?.id) return stop();
    if (!video.isConnected || video.error ||
        entry.source !== playbackUrl(video)) {
      remove(video);
      return;
    }
    const r = video.getBoundingClientRect();
    const left = Math.max(0, r.left), right = Math.min(innerWidth, r.right);
    const top = Math.max(0, r.top), bottom = Math.min(innerHeight, r.bottom);
    const width = right - left;
    const fullscreen = document.fullscreenElement;
    const hidden = document.hidden || entry.visible === false || width < 105 || bottom - top < 65 ||
      document.pictureInPictureElement === video ||
      (fullscreen && !fullscreen.contains(video) && !fullscreen.contains(video.getRootNode().host)) ||
      (video.checkVisibility && !video.checkVisibility({ checkOpacity: true, checkVisibilityCSS: true }));

    if (hidden) {
      entry.host.remove();
      return;
    }

    // Keep the player's own DOM and controls intact. A manual popover works above fullscreen players.
    const host = entry.host;
    if (!host.isConnected) document.documentElement.append(host);
    if (fullscreen && typeof host.showPopover === 'function') {
      host.popover = 'manual';
      if (!host.matches(':popover-open')) host.showPopover();
    } else if (host.hasAttribute('popover')) {
      host.removeAttribute('popover');
    }
    const x = Math.round(right - 9), y = Math.round(top + 9);
    const placement = x + ',' + y + ',' + width;
    if (entry.placement !== placement) {
      entry.placement = placement;
      host.style.setProperty('left', x + 'px', 'important');
      host.style.setProperty('top', y + 'px', 'important');
      host.style.setProperty('max-width', Math.floor(width - 18) + 'px', 'important');
      entry.bar.classList.toggle('compact', width < 268);
    }
  }

  function layout() {
    frame = 0;
    for (const [video, entry] of overlays) position(video, entry);
  }

  function schedule() {
    if (overlays.size && !frame) frame = requestAnimationFrame(layout);
  }

  function note(entry, message, duration = 5000) {
    clearTimeout(entry.timeout);
    entry.panel.classList.remove('qualities');
    entry.panel.replaceChildren();
    entry.panel.textContent = message;
    if (duration) entry.timeout = setTimeout(() => entry.panel.replaceChildren(), duration);
  }

  async function handoff(video, entry, url, format) {
    if (entry.busy || !url || overlays.get(video) !== entry || playbackUrl(video) !== entry.source) return;
    entry.busy = true;
    entry.download.disabled = true;
    note(entry, 'Opening Namao…', 0);
    try {
      const result = await api.runtime.sendMessage({ video: true, urls: [url], format });
      if (result?.error) note(entry, result.error, 8000);
      else note(entry, result?.accepted ? 'Added to Namao' : 'Download canceled', 2500);
    } catch {
      note(entry, 'Reload this tab to reconnect the Namao extension.');
    } finally {
      entry.busy = false;
      entry.download.disabled = false;
    }
  }

  function choice(entry, label, run) {
    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = label;
    button.title = label;
    button.onclick = e => {
      e.stopPropagation();
      if (e.isTrusted) run();
    };
    entry.panel.append(button);
  }

  async function chooseQuality(video, entry, url) {
    entry.busy = true;
    entry.download.disabled = true;
    note(entry, 'Looking up available qualities…', 0);
    try {
      const result = await api.runtime.sendMessage({ video: true, urls: [url], listQualities: true });
      if (entry !== overlays.get(video) || youtubeUrl(video) !== url) return;
      if (!result?.choices?.length)
        return note(entry, result?.error || 'No qualities returned. Check that the updated Namao app is running.', 9000);
      note(entry, 'Choose video quality · audio included', 0);
      entry.panel.classList.add('qualities');
      for (const item of result.choices) {
        choice(entry, item.label, () => handoff(video, entry, url, item.format));
      }
      choice(entry, 'Cancel', () => note(entry, ''));
      entry.panel.scrollTop = 0;
    } catch {
      note(entry, 'Reload this tab and check the Namao browser connection.', 7000);
    } finally {
      entry.busy = false;
      entry.download.disabled = false;
    }
  }

  async function download(video, entry) {
    if (entry.busy || playbackUrl(video) !== entry.source) return;
    if (video.mediaKeys || encrypted.has(video)) return note(entry, 'Protected video cannot be downloaded.');
    const youtube = youtubeUrl(video);
    if (youtube) return chooseQuality(video, entry, youtube);
    const url = direct(entry.source);
    if (url) {
      const path = new URL(url).pathname;
      if (/\.(mpd|m4s|cmfv|ism)($|\/)/i.test(path))
        return note(entry, 'This player uses an unsupported segmented stream.');
      return handoff(video, entry, url);
    }
    if (video.srcObject || !entry.source.startsWith('blob:'))
      return note(entry, 'This player has no downloadable file link.');

    // A file Blob can be saved only in the owning browser. MediaSource URLs cannot be fetched.
    try {
      const response = await fetch(entry.source, { credentials: 'omit', referrerPolicy: 'no-referrer' });
      const mime = response.headers.get('content-type')?.split(';')[0].toLowerCase();
      await response.body?.cancel();
      if (overlays.get(video) !== entry) return;
      if (response.ok && mime?.startsWith('video/')) {
        const ext = ({ 'video/mp4': 'mp4', 'video/webm': 'webm', 'video/ogg': 'ogv',
          'video/quicktime': 'mov' })[mime] || 'video';
        note(entry, 'This file is stored in your browser.', 0);
        choice(entry, 'Save video in browser', () => {
          const link = document.createElement('a');
          link.download = 'video.' + ext;
          link.href = entry.source;
          link.click();
          note(entry, 'Sent to browser downloads');
        });
        return;
      }
    } catch { /* MediaSource or unavailable object URL */ }
    if (overlays.get(video) !== entry) return;

    // Performance entries are scoped to this frame but can include other players.
    // Offer candidates for confirmation, never guess or send them on playback.
    const declared = Array.from(video.querySelectorAll('source[src]'), s => direct(s.src)).filter(Boolean);
    const playlists = performance.getEntriesByType('resource').reverse()
      .map(r => direct(r.name)).filter(u => u && /\.m3u8$/i.test(new URL(u).pathname));
    const candidates = [...new Set([...declared, ...playlists])].filter(u => !/\.(mpd|m4s|cmfv)$/i.test(new URL(u).pathname));
    if (!candidates.length)
      return note(entry, 'No direct video file or HLS playlist found. This player may use separate audio and video streams.', 7000);
    note(entry, 'Choose a source found in this player’s frame', 0);
    for (const item of candidates.slice(0, 8)) {
      const parsed = new URL(item);
      choice(entry, parsed.host + ' · ' + parsed.pathname.split('/').pop(), () => handoff(video, entry, item));
    }
    choice(entry, 'Cancel', () => note(entry, ''));
  }

  function revealRestore(entry) {
    clearTimeout(entry.fade);
    entry.bar.classList.remove('idle');
    entry.fade = setTimeout(() => entry.bar.classList.add('idle'), 1600);
  }

  function minimize(entry, value) {
    entry.minimized = value;
    entry.bar.classList.toggle('minimized', value);
    const toggle = entry.toggle;
    toggle.title = value ? 'Restore download controls' : 'Minimize download controls';
    toggle.setAttribute('aria-label', toggle.title);
    toggle.setAttribute('aria-expanded', String(!value));
    toggle.textContent = value ? '↙' : '−';
    if (value) revealRestore(entry);
    else {
      clearTimeout(entry.fade);
      entry.bar.classList.remove('idle');
    }
  }

  function attach(video) {
    if (signal.aborted || !video.isConnected || overlays.has(video) || !video.videoWidth) return;
    const source = playbackUrl(video);
    if (!source || dismissed.get(video) === source) return;
    const host = document.createElement('div');
    host.setAttribute('data-rill-video', '');
    host.style.cssText = 'all:initial!important;position:fixed!important;z-index:2147483647!important;' +
      'inset:auto!important;display:block!important;transform:translateX(-100%)!important;' +
      'width:max-content!important;pointer-events:none!important;overflow:visible!important;';
    const shadow = host.attachShadow({ mode: 'closed' });
    const style = document.createElement('style');
    style.textContent = [
      '*{box-sizing:border-box;font:600 13px/1.35 "Segoe UI",Arial,sans-serif;color:white;direction:ltr}',
      '.bar,.panel{pointer-events:auto;background:#102824;border:1px solid #ffffff54;border-radius:7px;box-shadow:0 2px 9px #0005}',
      '.bar{display:flex;width:max-content;margin-left:auto;align-items:center;background:#0d493a;overflow:hidden}',
      'button{display:flex;align-items:center;gap:7px;cursor:pointer;padding:8px 11px;border:0;background:transparent;white-space:nowrap}',
      'button:hover,button:focus-visible{background:#ffffff29}button:focus-visible{outline:2px solid white;outline-offset:-3px}',
      'button:disabled{opacity:.65;cursor:wait}.compact span{display:none}',
      '.close,.toggle{padding:0 8px;border-left:1px solid #ffffff4a;font:18px/1 Arial,sans-serif;height:30px}',
      '.minimized{background:#102824e8;border-radius:50%;transition:opacity .18s}',
      '.minimized button:not(.toggle),.minimized+.panel{display:none}',
      '.minimized .toggle{width:27px;height:27px;justify-content:center;padding:0;border:0}',
      '.minimized.idle:not(:has(:focus-visible)){opacity:0;pointer-events:none}',
      '.panel{padding:9px 11px;margin-top:5px;width:265px;max-width:100%;overflow:auto;max-height:190px;font-weight:400}',
      '.panel:empty{display:none}.panel button{display:block;text-overflow:ellipsis;overflow:hidden;width:100%;text-align:left;padding:7px 3px}',
      '.qualities{max-height:min(365px,56vh);width:273px;scrollbar-width:thin}.qualities button{border-top:1px solid #ffffff25;margin-top:3px;font-variant-numeric:tabular-nums}'
    ].join('');
    const bar = document.createElement('div');
    bar.className = 'bar';
    const button = document.createElement('button');
    button.type = 'button';
    button.title = 'Download this video with Namao';
    button.setAttribute('aria-label', 'Download this video');
    const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
    svg.setAttribute('width', '16');
    svg.setAttribute('height', '16');
    svg.setAttribute('viewBox', '0 0 16 16');
    const path = document.createElementNS(svg.namespaceURI, 'path');
    path.setAttribute('d', 'M8 1v9m-4-4 4 4 4-4M2 11v3h12v-3');
    path.setAttribute('style', 'stroke:white;stroke-width:1.8;stroke-linecap:round;stroke-linejoin:round;fill:none');
    svg.append(path);
    const label = document.createElement('span');
    label.textContent = 'Download this video';
    button.append(svg, label);
    const toggle = document.createElement('button');
    toggle.type = 'button';
    toggle.className = 'toggle';
    const close = document.createElement('button');
    close.className = 'close';
    close.type = 'button';
    close.textContent = '×';
    close.title = 'Hide for this video';
    close.setAttribute('aria-label', close.title);
    const panel = document.createElement('div');
    panel.className = 'panel';
    panel.setAttribute('role', 'status');
    bar.append(button, toggle, close);
    shadow.append(style, bar, panel);
    const entry = { source, host, bar, panel, toggle, download: button };
    minimize(entry, false);
    overlays.set(video, entry);
    visibility.observe(video);
    for (const type of ['pointerdown', 'mousedown', 'mouseup', 'dblclick', 'click'])
      shadow.addEventListener(type, e => e.stopPropagation());
    button.onclick = e => { if (e.isTrusted) void download(video, entry); };
    toggle.onclick = e => {
      if (!e.isTrusted) return;
      minimize(entry, !entry.minimized);
      if (e.detail) toggle.blur();
    };
    shadow.addEventListener('keydown', e => {
      if ([' ', 'Enter', 'Escape'].includes(e.key)) e.stopPropagation();
      if (e.isTrusted && e.key === 'Escape' && !entry.minimized) {
        minimize(entry, true);
        toggle.focus({ preventScroll: true });
      }
    });
    close.onclick = e => {
      if (!e.isTrusted) return;
      dismissed.set(video, source);
      remove(video);
    };
    position(video, entry);
    if (overlays.size && !timer) timer = setInterval(schedule, 400);
  }

  function watch(root) {
    if (!watched.has(root)) {
      watched.add(root);
      for (const type of ['playing', 'timeupdate', 'loadeddata', 'emptied', 'error', 'encrypted']) {
        root.addEventListener(type, event => {
          const video = event.target;
          if (!(video instanceof HTMLVideoElement)) return;
          if (type === 'encrypted') { encrypted.add(video); return; }
          if (type === 'emptied' || type === 'error') {
            encrypted.delete(video);
            remove(video);
          } else attach(video);
        }, { capture: true, signal });
      }
      root.addEventListener('scroll', schedule, { capture: true, passive: true, signal });
    }
    for (const video of root.querySelectorAll('video')) attach(video);
  }

  function show() {
    dismissed = new WeakMap();
    for (const entry of overlays.values()) minimize(entry, false);
    watch(document);
    return { active: true, found: overlays.size > 0 };
  }

  function stop() {
    lifetime.abort();
    for (const video of overlays.keys()) remove(video);
    visibility.disconnect();
    if (frame) cancelAnimationFrame(frame);
    if (api.runtime?.id) {
      api.runtime.onMessage.removeListener(onMessage);
      api.storage.onChanged.removeListener(onSites);
    }
    delete globalThis.rillVideoControls;
  }

  function onSites(changes, area) {
    const pattern = 'https://' + location.hostname + '/*';
    if (area !== 'local' || location.protocol !== 'https:' || !changes.autoHosts) return;
    const { oldValue = [], newValue = [] } = changes.autoHosts;
    if (oldValue.includes(pattern) && !newValue.includes(pattern)) stop();
  }

  function onMessage(request, sender, reply) {
    if (sender.id !== api.runtime.id || sender.url !== api.runtime.getURL('popup.html') ||
        request?.action !== 'stop') return;
    stop();
    reply(true);
  }

  // Media events don't cross a shadow boundary. Discover players mounted after page load on interaction.
  document.addEventListener('pointerover', e => {
    for (const el of e.composedPath()) {
      if (el.shadowRoot && !watched.has(el.shadowRoot)) watch(el.shadowRoot);
    }
  }, { passive: true, capture: true, signal });
  document.addEventListener('pointermove', e => {
    for (const [video, entry] of overlays) {
      if (!entry.minimized || !entry.host.isConnected) continue;
      const rect = video.getBoundingClientRect();
      if (e.clientX >= rect.left && e.clientX <= rect.right && e.clientY >= rect.top && e.clientY <= rect.bottom)
        revealRestore(entry);
    }
  }, { passive: true, capture: true, signal });
  window.addEventListener('resize', schedule, { signal });
  document.addEventListener('visibilitychange', schedule, { signal });
  document.addEventListener('fullscreenchange', schedule, { signal });
  window.addEventListener('pagehide', e => { if (!e.persisted) stop(); }, { signal });
  window.addEventListener('pageshow', async e => {
    if (!e.persisted) return;
    try {
      const result = await api.runtime.sendMessage({ action: 'checkAuto' });
      if (!result?.active) stop();
      else watch(document);
    } catch { stop(); }
  }, { signal });
  api.storage.onChanged.addListener(onSites);
  api.runtime.onMessage.addListener(onMessage);
  globalThis.rillVideoControls = { show };
  return show();
})();

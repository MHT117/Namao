// Disposable profile with a native port stub. Only a test copy gets permission for the two fixture origins.
// Its YouTube page and video bytes are fulfilled locally by the test.
const assert = require('node:assert/strict');
const http = require('node:http');
const path = require('node:path');
const fs = require('node:fs');
const { chromium } = require('playwright');
const source = path.resolve(process.argv[2] || 'browser');
const ext = fs.mkdtempSync(path.join(require('node:os').tmpdir(), 'Namao-video-'));
fs.cpSync(source, ext, { recursive: true });
const file = path.join(ext, 'manifest.json');
const manifest = JSON.parse(fs.readFileSync(file, 'utf8'));
assert.deepEqual(manifest.host_permissions, ['https://www.youtube.com/*']);
assert.deepEqual(manifest.optional_host_permissions, ['https://*/*']);
assert.equal(manifest.content_scripts, undefined);
manifest.host_permissions = ['http://127.0.0.1/*', 'https://www.youtube.com/*'];
fs.writeFileSync(file, JSON.stringify(manifest));
const output = path.resolve('.test-data');
const html = '<!doctype html><meta charset="utf-8"><title>Rill playback test</title>' +
  '<style>body{background:#f6f8fc;margin:35px;font:16px system-ui}video{width:560px;height:315px;background:#172845;display:block}</style>' +
  '<section id="player"></section>';
let bytes;
const server = http.createServer((req, res) => {
  if (/^\/video/.test(req.url)) {
    res.writeHead(200, { 'Content-Type': 'video/webm', 'Content-Length': bytes.length, 'Cache-Control': 'no-store' });
    res.end(bytes);
  } else if (req.url.startsWith('/movie.m3u8')) {
    res.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl' });
    res.end('#EXTM3U\n#EXT-X-ENDLIST\n');
  } else {
    res.writeHead(200, { 'Content-Type': 'text/html' });
    res.end(html);
  }
});

async function makeClip(page) {
  const base64 = await page.evaluate(async () => {
    const canvas = document.createElement('canvas');
    canvas.width = 560;
    canvas.height = 315;
    const ctx = canvas.getContext('2d');
    const stream = canvas.captureStream(25);
    const recorder = new MediaRecorder(stream, { mimeType: 'video/webm;codecs=vp8' });
    const result = new Promise(resolve => {
      recorder.ondataavailable = ({ data }) => {
        const reader = new FileReader();
        reader.onload = () => resolve(reader.result.split(',')[1]);
        reader.readAsDataURL(data);
      };
    });
    recorder.start();
    for (let i = 0; i < 28; i++) {
      ctx.fillStyle = '#152844';
      ctx.fillRect(0, 0, 560, 315);
      ctx.fillStyle = '#7ecdfa';
      ctx.beginPath();
      ctx.arc(240 + i * 3, 152, 37, 0, Math.PI * 2);
      ctx.fill();
      await new Promise(r => setTimeout(r, 42));
    }
    recorder.stop();
    return result;
  });
  return Buffer.from(base64, 'base64');
}

async function play() {
  const video = document.createElement('video');
  video.muted = true;
  video.controls = true;
  video.loop = true;
  const source = document.createElement('source');
  source.src = '/video.webm?q=one%2Btwo';
  video.append(source);
  document.getElementById('player').append(video);
  await video.play();
}

(async () => {
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const origin = 'http://127.0.0.1:' + server.address().port;
  const context = await chromium.launchPersistentContext('', {
    channel: process.env.RILL_BROWSER || 'msedge', headless: true, viewport: { width: 860, height: 610 },
    args: ['--disable-extensions-except=' + ext, '--load-extension=' + ext, '--autoplay-policy=no-user-gesture-required']
  });
  try {
    const worker = context.serviceWorkers()[0] || await context.waitForEvent('serviceworker', { timeout: 6000 });
    await worker.evaluate(live => {
      globalThis.received = [];
      const native = chrome.runtime.connectNative.bind(chrome.runtime);
      chrome.runtime.connectNative = host => {
        let accept;
        return {
          onDisconnect: { addListener() {} },
          onMessage: { addListener(fn) { accept = fn; } },
          postMessage(request) {
            received.push({ host, ...request });
            if (request.listQualities) {
              if (live) {
                const bridge = native(host);
                bridge.onMessage.addListener(response => {
                  globalThis.liveResponse = response;
                  accept(response);
                  bridge.disconnect();
                });
                bridge.onDisconnect.addListener(() => {
                  if (chrome.runtime.lastError) {
                    globalThis.liveResponse = { error: chrome.runtime.lastError.message };
                    accept(liveResponse);
                  }
                });
                bridge.postMessage(request);
              } else {
                accept({ accepted: true, choices: [
                  { format: '137+140', label: '1080p · MP4 · ≈ 80 MiB' },
                  { format: '18', label: '360p · MP4 · ≈ 8 MiB' }
                ] });
              }
              return;
            }
            accept({ accepted: true });
          },
          disconnect() {}
        };
      };
    }, process.env.RILL_NATIVE_YOUTUBE === '1');
    const page = context.pages()[0];
    page.on('pageerror', error => console.error('Playback page error:', error.message));
    page.setDefaultTimeout(5000);
    await page.goto(origin);
    bytes = await makeClip(page);
    const overlay = page.locator('[data-rill-video]');
    assert.equal(await overlay.count(), 0);
    const activate = async () => {
      const result = await worker.evaluate(async () => showVideo((await chrome.tabs.query({active:true, currentWindow:true}))[0]));
      assert.equal(result.active, true, result.error);
    };
    await page.evaluate(play);
    await page.waitForTimeout(220);
    assert.equal(await overlay.count(), 0);
    await activate();
    await overlay.waitFor({ state: 'visible' });
    await page.locator('video').evaluate(v => v.pause());
    const box = await overlay.boundingBox();
    assert.ok(box.width > 155 && box.x >= 35 && box.x + box.width <= 595 && box.y >= 35 && box.y < 105, JSON.stringify(box));
    assert.equal(await worker.evaluate(() => received.length), 0);
    fs.mkdirSync(output, { recursive: true });
    await page.screenshot({ path: path.join(output, 'playing-video.png') });
    console.log('PASS  actual video playback, dynamic source element, pause and bounds, no automatic handoff');

    async function verifyClick(locator, url) {
      const before = await worker.evaluate(() => received.length);
      await locator.click({ position: { x: 40, y: 17 } });
      const latest = await worker.evaluate(async previous => {
        for (let i = 0; i < 60 && received.length === previous; i++) await new Promise(r => setTimeout(r, 25));
        return received.at(-1);
      }, before);
      assert.deepEqual(latest, { host: 'app.rill.downloads', urls: [url], video: true, capture: false });
      assert.equal(await worker.evaluate(() => received.length), before + 1);
    }

    await verifyClick(overlay, origin + '/video.webm?q=one%2Btwo');
    console.log('PASS  trusted click hands the exact current source to the native port');
    await page.evaluate(() => {
      const button = document.createElement('button');
      button.id = 'fs';
      button.textContent = 'Fullscreen';
      button.onclick = () => document.getElementById('player').requestFullscreen()
        .catch(error => { button.dataset.denied = error.message; });
      document.body.append(button);
    });
    await page.locator('#fs').click();
    await page.waitForFunction(() => !!document.fullscreenElement || !!document.querySelector('#fs').dataset.denied);
    if (await page.evaluate(() => !!document.fullscreenElement)) {
      await page.waitForFunction(() => document.querySelector('[data-rill-video]')?.matches(':popover-open'));
      await page.evaluate(() => document.exitFullscreen());
      await page.waitForFunction(() => !document.querySelector('[data-rill-video]')?.hasAttribute('popover'));
      console.log('PASS  fullscreen overlay and exit');
    } else console.log('SKIP  browser declined fullscreen:', await page.locator('#fs').getAttribute('data-denied'));
    await page.locator('video').evaluate(v => { v.style.width = '400px'; v.style.marginTop = '100px'; });
    await page.waitForFunction(() => {
      const box = document.querySelector('[data-rill-video]')?.getBoundingClientRect();
      return box && box.right < 435 && box.top >= 100;
    });
    const moved = await overlay.boundingBox();
    await page.mouse.click(moved.x + moved.width - 13, moved.y + 16);
    await overlay.waitFor({ state: 'detached' });
    await page.locator('video').evaluate(v => v.play());
    await page.waitForTimeout(600);
    assert.equal(await overlay.count(), 0);
    await page.locator('video').evaluate(v => { v.src = '/video2.webm'; return v.play(); });
    await overlay.waitFor();
    await verifyClick(overlay, origin + '/video2.webm');
    console.log('PASS  layout changes, dismiss, source replacement, no duplicate buttons');

    const bar = await overlay.boundingBox();
    await page.mouse.click(bar.x + bar.width - 45, bar.y + 16);
    await page.waitForFunction(() => document.querySelector('[data-rill-video]')?.offsetWidth < 50);
    await activate();
    await page.waitForFunction(() => document.querySelector('[data-rill-video]')?.offsetWidth > 155);
    assert.equal(await overlay.count(), 1);
    console.log('PASS  minimize, restore and repeated activation');

    await page.evaluate(() => {
      document.querySelector('video').remove();
      const frame = document.createElement('iframe');
      frame.width = '660'; frame.height = '410'; frame.src = '/embedded';
      document.body.append(frame);
    });
    await overlay.waitFor({ state: 'detached' });
    const embedded = await (await page.locator('iframe').elementHandle()).contentFrame();
    await embedded.evaluate(play);
    await activate();
    const inside = embedded.locator('[data-rill-video]');
    await inside.waitFor();
    await verifyClick(inside, origin + '/video.webm?q=one%2Btwo');
    console.log('PASS  removed player cleanup and embedded frame playback');

    await page.goto(origin + '/blob');
    await page.evaluate(async () => {
      const video = document.createElement('video');
      video.muted = true; video.loop = true;
      video.src = URL.createObjectURL(await (await fetch('/video.webm')).blob());
      document.body.append(video);
      await video.play();
    });
    await activate();
    await overlay.click({ position: { x: 45, y: 18 } });
    await page.waitForFunction(() => document.querySelector('[data-rill-video]')?.offsetHeight > 70);
    const blobBox = await overlay.boundingBox();
    const event = page.waitForEvent('download');
    await page.mouse.click(blobBox.x + 85, blobBox.y + blobBox.height - 25);
    const download = await event;
    assert.deepEqual(fs.readFileSync(await download.path()), bytes);
    assert.equal(await worker.evaluate(() => received.length), 3);
    console.log('PASS  file Blob saves byte-for-byte through the browser');

    await page.goto(origin + '/adaptive');
    await page.evaluate(async () => {
      const player = document.createElement('video');
      player.muted = true; player.loop = true;
      document.body.append(player);
      const movie = await (await fetch('/video.webm')).arrayBuffer();
      await (await fetch('/movie.m3u8?token=123')).text();
      const source = new MediaSource();
      player.src = URL.createObjectURL(source);
      await new Promise(resolve => source.addEventListener('sourceopen', resolve, { once: true }));
      const parts = source.addSourceBuffer('video/webm; codecs="vp8"');
      const done = new Promise(resolve => parts.addEventListener('updateend', resolve, { once: true }));
      parts.appendBuffer(movie);
      await done;
      source.endOfStream();
      await player.play();
    });
    await activate();
    await overlay.click({ position: { x: 45, y: 18 } });
    await page.waitForFunction(() => document.querySelector('[data-rill-video]')?.offsetHeight > 110);
    const options = await overlay.boundingBox();
    assert.equal(await worker.evaluate(() => received.length), 3);
    await page.mouse.click(options.x + 75, options.y + options.height - 56);
    await page.waitForTimeout(200);
    assert.deepEqual(await worker.evaluate(() => received.at(-1).urls), [origin + '/movie.m3u8?token=123']);
    console.log('PASS  MediaSource offers a frame-local HLS candidate and waits for selection');
    // Reuse local video bytes with a YouTube origin to test the player without relying on its page layout.
    await page.route('https://www.youtube.com/**', route => route.fulfill(
      route.request().url().includes('video.webm') ? { body: bytes, contentType: 'video/webm' } :
      { body: html, contentType: 'text/html' }));
    const watch = 'https://www.youtube.com/watch?v=aqz-KE-bpKQ';
    const autoSites = await worker.evaluate(async () => (await refreshSites()).matches);
    assert.deepEqual(autoSites, ['https://www.youtube.com/*']);
    await page.goto(watch + '&list=irrelevant&t=8');
    await page.evaluate(play);
    await overlay.waitFor();
    assert.equal(await worker.evaluate(() => received.length), 4);
    await worker.evaluate(() => refreshSites({youtubePaused:true}));
    await overlay.waitFor({state:'detached'});
    await page.reload();
    await page.evaluate(play);
    await page.waitForTimeout(300);
    assert.equal(await overlay.count(), 0);
    await worker.evaluate(() => refreshSites({youtubePaused:false}));
    await page.reload();
    await page.evaluate(play);
    await overlay.waitFor();
    assert.equal(await worker.evaluate(() => received.length), 4);
    console.log('PASS  YouTube appears automatically, pause removes it from open and future pages, resume works, no native message');
    await overlay.click({ position: { x: 40, y: 18 } });
    if (process.env.RILL_NATIVE_YOUTUBE) {
      const result = await worker.evaluate(async () => {
        for (let i = 0; i < 650 && !globalThis.liveResponse; i++) await new Promise(r => setTimeout(r, 100));
        return globalThis.liveResponse;
      });
      assert.ok(result?.choices?.length > 1, result?.error || 'Native list unavailable');
      console.log('PASS  live native bridge returned ' + result.choices.length + ' public qualities');
    }
    await page.waitForFunction(() => document.querySelector('[data-rill-video]')?.offsetHeight > 145);
    const picker = await overlay.boundingBox();
    const query = await worker.evaluate(() => received.at(-1));
    assert.equal(query.listQualities, true);
    assert.deepEqual(query.urls, [watch]);
    await page.screenshot({ path: path.join(output, 'youtube-qualities.png') });
    await page.mouse.click(picker.x + 70, picker.y + 86);
    await page.waitForTimeout(200);
    const chosen = await worker.evaluate(() => received.at(-1));
    assert.deepEqual(chosen.urls, [watch]);
    assert.equal(chosen.format, process.env.RILL_NATIVE_YOUTUBE
      ? await worker.evaluate(() => liveResponse.choices[0].format) : '137+140');
    assert.equal(chosen.video, true);
    console.log('PASS  YouTube quality click hands off the chosen format and one canonical watch link');
  } finally { await context.close(); }
})().catch(e => { console.error(e); process.exitCode = 1; }).finally(() => {
  server.close();
  if (path.dirname(ext) === require('node:os').tmpdir() && path.basename(ext).startsWith('Namao-video-'))
    fs.rmSync(ext, { recursive: true, force: true });
});

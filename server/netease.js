'use strict';
/**
 * NetEase Cloud Music (网易云音乐) control through the Chrome DevTools Protocol.
 *
 * The desktop client is a CEF app: when it is started with
 *   --remote-debugging-port=9222
 * it exposes its renderer, which lets us drive the player bar precisely
 * (play mode, progress, seek) instead of guessing pixel positions.
 */
const { execFile } = require('child_process');
const fs = require('fs');
const path = require('path');
const { listTargets, connectPage } = require('../tools/cdp.js');

const CDP_PORT = Number(process.env.MR_CDP_PORT || 9222);
const MODES = {
  heartbeat: '心动模式',
  loop: '列表循环',
  singleloop: '单曲循环',
  shuffle: '随机播放',
  order: '顺序播放',
};
const MODE_ORDER = ['heartbeat', 'loop', 'singleloop', 'shuffle', 'order'];

let channel = null;
let channelAt = 0;

function delay(ms) {
  return new Promise((r) => setTimeout(r, ms));
}

async function getChannel() {
  if (channel && !channel.closed && Date.now() - channelAt < 30000) return channel;
  if (channel) {
    try { channel.close(); } catch {}
    channel = null;
  }
  const { channel: ch } = await connectPage(CDP_PORT);
  channel = ch;
  channelAt = Date.now();
  return channel;
}

function dropChannel() {
  if (channel) {
    try { channel.close(); } catch {}
  }
  channel = null;
}

const READ_MODE = `(() => {
  const footer = document.querySelector('footer');
  if (!footer) return { error: 'no-footer' };
  const known = ['heartbeat', 'loop', 'singleloop', 'shuffle', 'order'];
  let el = null;
  for (const k of known) {
    el = footer.querySelector('.cmd-icon-' + k);
    if (el) break;
  }
  if (!el) {
    el = [...footer.querySelectorAll('span[class*="cmd-icon"]')].find((e) =>
      /心动模式|列表循环|单曲循环|随机播放|顺序播放/.test(e.getAttribute('title') || ''));
  }
  if (!el) return { error: 'no-mode-button' };
  const r = el.getBoundingClientRect();
  const cls = String(el.className);
  const m = cls.match(/cmd-icon-([a-z]+)/);
  return {
    mode: m ? m[1] : '',
    title: el.getAttribute('title') || '',
    rect: { x: r.x, y: r.y, w: r.width, h: r.height },
  };
})()`;

const READ_PROGRESS = `(() => {
  const footer = document.querySelector('footer');
  if (!footer) return null;
  const bar = footer.querySelector('[aria-label="播放进度调节"], .slider-default');
  let rect = null;
  let text = '';
  let positionMs = null;
  let durationMs = null;
  const toMs = (a, b) => (Number(a) * 60 + Number(b)) * 1000;
  if (bar) {
    const r = bar.getBoundingClientRect();
    rect = { x: r.x, y: r.y, w: r.width, h: r.height };
    text = (bar.textContent || '').trim();
    const m = text.match(/(\\d+):(\\d+)\\s*\\/\\s*(\\d+):(\\d+)/);
    if (m) { positionMs = toMs(m[1], m[2]); durationMs = toMs(m[3], m[4]); }
  }
  /* 兜底：进度条里的 range 控件（value / max 单位是秒，aria-valuetext 可能是秒数或 mm:ss） */
  if (!(durationMs > 0)) {
    const rng = footer.querySelector('input[type=range]');
    if (rng) {
      const max = Number(rng.max);
      let value = Number(rng.value);
      const avt = String(rng.getAttribute('aria-valuetext') || '').trim();
      if (avt) {
        const mm = avt.match(/(\\d+):(\\d+)\\s*\\/\\s*(\\d+):(\\d+)/);
        if (mm) { positionMs = toMs(mm[1], mm[2]); durationMs = toMs(mm[3], mm[4]); }
        else if (avt !== '' && Number.isFinite(Number(avt))) value = Number(avt);
      }
      if (!(durationMs > 0) && Number.isFinite(max) && max > 0 && Number.isFinite(value)) {
        durationMs = Math.round(max * 1000);
        positionMs = Math.round(Math.max(0, Math.min(value, max)) * 1000);
      }
    }
  }
  if (!rect || rect.w <= 0) return null;
  return {
    text,
    positionMs,
    durationMs,
    rect,
  };
})()`;

/*
 * 从网易云自己的播放控制条（页面底部 footer）里读当前曲目信息。
 * 2025 年底之后的版本（如 3.1.46）不再向 Windows 的 SMTC 注册会话，
 * 这时只能从页面上读：歌名 / 歌手 / 播放状态 / 进度 / 各个按钮的位置。
 * 所有字段都可能因为版本改版而缺失，所以每一项都有默认值 / 兜底。
 */
const READ_PLAYER = `(() => {
  const footer = document.querySelector('footer');
  if (!footer) return { error: 'NO_FOOTER' };
  const norm = (s) => String(s == null ? '' : s).replace(/\\s+/g, ' ').trim();
  const rectOf = (el) => {
    if (!el) return null;
    try {
      const r = el.getBoundingClientRect();
      if (!(r.width > 0 && r.height > 0)) return null;
      return { x: r.x, y: r.y, w: r.width, h: r.height };
    } catch (e) { return null; }
  };

  /* 歌名 / 歌手：迷你播放条里的标题容器 */
  let titleEl = footer.querySelector('[data-testid="tid_minibar_title"] .main-title');
  if (!titleEl) titleEl = footer.querySelector('.main-title');
  let title = '';
  if (titleEl) {
    const clone = titleEl.cloneNode(true);
    /* .main-title 里会夹着 VIP / 标签等徽章节点，去掉它们只留歌名文字 */
    clone.querySelectorAll('.vip-tag, .cmd-tag, [class*="vip"], [class*="VIP"], svg, img').forEach((n) => n.remove());
    title = norm(clone.textContent);
    if (!title) title = norm(titleEl.textContent);
    /* 歌名太长时网易云会在里面把整段文字复制两份做滚动字幕，合并回一份 */
    const half = Math.floor(title.length / 2);
    if (half > 0 && title.length % 2 === 0 && title.slice(0, half) === title.slice(half)) title = title.slice(0, half).trim();
  }
  let authorEl = footer.querySelector('[data-testid="tid_minibar_title"] .author');
  if (!authorEl) authorEl = footer.querySelector('.author');
  const artist = authorEl ? norm(authorEl.textContent) : '';

  /* 播放 / 暂停：两个图标随状态互换 class，只认当前可见的那一个 */
  const visible = (el) => !!rectOf(el);
  let playIcon = footer.querySelector('span.cmd-icon-play');
  let pauseIcon = footer.querySelector('span.cmd-icon-pause');
  if (!visible(playIcon)) playIcon = null;
  if (!visible(pauseIcon)) pauseIcon = null;
  let statusHint = '';
  if (!playIcon && !pauseIcon) {
    /* 兜底：按按钮的 title / aria-label 文字判断 */
    const all = [...footer.querySelectorAll('[title], [aria-label]')].filter(visible);
    const label = (el) => norm((el.getAttribute('aria-label') || '') + ' ' + (el.getAttribute('title') || '')).trim();
    pauseIcon = all.find((el) => /^(pause|暂停)/i.test(label(el))) || null;
    playIcon = all.find((el) => el !== pauseIcon && /^(play|播放（|播放$)/i.test(label(el))) || null;
    statusHint = 'label';
  }
  const icon = pauseIcon ? 'pause' : (playIcon ? 'play' : '');
  const status = icon === 'pause' ? 'playing' : (icon === 'play' ? 'paused' : 'closed');
  const iconEl = pauseIcon || playIcon || null;

  /* 上一首 / 下一首按钮 */
  const nextEl = footer.querySelector('.cmd-icon-next');
  const prevEl = footer.querySelector('.cmd-icon-pre') || footer.querySelector('.cmd-icon-prev');

  /* 进度：先用时间文字 mm:ss / mm:ss，读不到再退回 range 控件 */
  let positionMs = null;
  let durationMs = null;
  let progressText = '';
  const bar = footer.querySelector('[aria-label="播放进度调节"]') || footer.querySelector('.slider-default');
  const barRect = rectOf(bar);
  if (bar) {
    progressText = norm(bar.textContent);
    const m = progressText.match(/(\\d+):(\\d+)\\s*\\/\\s*(\\d+):(\\d+)/);
    if (m) {
      positionMs = (Number(m[1]) * 60 + Number(m[2])) * 1000;
      durationMs = (Number(m[3]) * 60 + Number(m[4])) * 1000;
    }
  }
  const rng = footer.querySelector('input[type=range]');
  if (rng) {
    const max = Number(rng.max);
    let value = Number(rng.value);
    const avt = norm(rng.getAttribute('aria-valuetext') || '');
    if (avt) {
      const mm = avt.match(/(\\d+):(\\d+)\\s*\\/\\s*(\\d+):(\\d+)/);
      if (mm) {
        positionMs = (Number(mm[1]) * 60 + Number(mm[2])) * 1000;
        durationMs = (Number(mm[3]) * 60 + Number(mm[4])) * 1000;
      } else if (Number.isFinite(Number(avt))) {
        value = Number(avt);
      }
    }
    if (!(durationMs > 0) && Number.isFinite(max) && max > 0 && Number.isFinite(value)) {
      durationMs = Math.round(max * 1000);
      positionMs = Math.round(Math.max(0, Math.min(value, max)) * 1000);
    }
  }

  /* 封面：播放条左上角的小封面（orpheus://cache/?http://...），取出里面的 http 地址 */
  let artUrl = '';
  try {
    const img = footer.querySelector('[data-testid="tid_btn_pc_minibar_vinyl"] img') ||
      footer.querySelector('.miniVinylWrapper img') || footer.querySelector('img');
    if (img) {
      const src = String(img.getAttribute('src') || '');
      const at = src.indexOf('http');
      /* 播放条里的缩略图只有 40x40，换成同一张图的 200x200 版本（CDN 支持） */
      if (at >= 0) artUrl = src.slice(at).replace(/thumbnail=\\d+y\\d+/, 'thumbnail=200y200');
    }
  } catch (e) {}

  return {
    title,
    artist,
    icon,
    status,
    statusHint,
    iconRect: rectOf(iconEl),
    nextRect: rectOf(nextEl),
    prevRect: rectOf(prevEl),
    barRect,
    positionMs,
    durationMs,
    progressText,
    artUrl,
  };
})()`;

/*
 * 点页面里的元素：用元素自己的 .click()（React 的 onClick 照常触发），
 * 不依赖真实鼠标命中。实测网易云 3.x 里 CDP 的 Input.dispatchMouseEvent
 * 会因为 elementFromPoint 取不到节点而落空（窗口最小化时更是如此）。
 */
function jsClickSelector(selectors) {
  return `(() => {
    const footer = document.querySelector('footer');
    if (!footer) return 'no-footer';
    const sels = ${JSON.stringify(selectors)};
    for (const s of sels) {
      const el = footer.querySelector(s);
      if (!el) continue;
      const r = el.getBoundingClientRect();
      if (r.width > 0 && r.height > 0) { el.click(); return 'clicked'; }
    }
    return 'no-button';
  })()`;
}
const JS_CLICK_NEXT = jsClickSelector(['.cmd-icon-next']);
const JS_CLICK_PREV = jsClickSelector(['.cmd-icon-pre', '.cmd-icon-prev']);

/* 播放 / 暂停是同一个按钮，图标 class 会在 cmd-icon-play / cmd-icon-pause 之间互换 */
const JS_CLICK_PLAYPAUSE = `(() => {
  const footer = document.querySelector('footer');
  if (!footer) return 'no-footer';
  const ok = (el) => {
    if (!el) return false;
    const r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0;
  };
  let el = footer.querySelector('span.cmd-icon-pause');
  if (!ok(el)) el = footer.querySelector('span.cmd-icon-play');
  if (!ok(el)) {
    const norm = (s) => String(s == null ? '' : s).replace(/\\s+/g, ' ').trim();
    const all = [...footer.querySelectorAll('[title], [aria-label]')].filter(ok);
    const label = (x) => norm((x.getAttribute('aria-label') || '') + ' ' + (x.getAttribute('title') || ''));
    el = all.find((x) => /^(pause|暂停)/i.test(label(x))) ||
      all.find((x) => /^(play|播放（|播放$)/i.test(label(x))) || null;
  }
  if (!ok(el)) return 'no-button';
  el.click();
  return 'clicked';
})()`;

const JS_CLICK_MODE = `(() => {
  const footer = document.querySelector('footer');
  if (!footer) return 'no-footer';
  const known = ['heartbeat', 'loop', 'singleloop', 'shuffle', 'order'];
  let el = null;
  for (const k of known) {
    el = footer.querySelector('.cmd-icon-' + k);
    if (el) break;
  }
  if (!el) {
    el = [...footer.querySelectorAll('span[class*="cmd-icon"]')].find((e) =>
      /心动模式|列表循环|单曲循环|随机播放|顺序播放/.test(e.getAttribute('title') || ''));
  }
  if (!el) return 'no-button';
  el.click();
  return 'clicked';
})()`;

async function clickAt(ch, x, y) {
  const seq = [
    { type: 'mouseMoved', x, y, button: 'none', clickCount: 0 },
    { type: 'mousePressed', x, y, button: 'left', clickCount: 1 },
    { type: 'mouseReleased', x, y, button: 'left', clickCount: 1 },
  ];
  for (const ev of seq) {
    await ch.send('Input.dispatchMouseEvent', ev);
    if (ev.type === 'mousePressed') await delay(40);
  }
}

/** True when the renderer is reachable (client started with the debug port). */
async function isAvailable() {
  try {
    const targets = await listTargets(CDP_PORT);
    return targets.some((t) => t.type === 'page' && /orpheus|网易云/.test((t.url || '') + (t.title || '')));
  } catch {
    return false;
  }
}

async function getMode() {
  const ch = await getChannel();
  const st = await ch.evaluate(READ_MODE);
  if (st && st.error) throw new Error(st.error);
  return { mode: st.mode, title: st.title || MODES[st.mode] || '' };
}

/**
 * Click the mode button until the requested mode is active.
 * NetEase cycles: heartbeat -> loop -> singleloop -> shuffle -> order -> heartbeat.
 */
async function setMode(target) {
  const want = String(target || '').trim();
  const key = MODES[want] ? want : Object.keys(MODES).find((k) => MODES[k] === want);
  if (!key) throw new Error('unknown mode: ' + target);
  const ch = await getChannel();
  let st = await ch.evaluate(READ_MODE);
  if (!st || st.error) throw new Error(st && st.error ? st.error : 'mode button unavailable');
  const guard = MODE_ORDER.length + 1;
  let clicks = 0;
  while (st.mode !== key && clicks < guard) {
    if (!st.rect || st.rect.w <= 0) throw new Error('mode button is not laid out');
    const res = await ch.evaluate(JS_CLICK_MODE);
    if (res !== 'clicked') throw new Error('mode button click failed: ' + res);
    await delay(620);
    st = await ch.evaluate(READ_MODE);
    if (!st || st.error) throw new Error(st && st.error ? st.error : 'mode button lost');
    clicks++;
  }
  return { mode: st.mode, title: st.title, clicks, ok: st.mode === key };
}

async function getProgress() {
  const ch = await getChannel();
  const p = await ch.evaluate(READ_PROGRESS);
  if (!p) return null;
  delete p.rect;
  return p;
}

/**
 * 点击进度条的某个比例位置（0..1），并核对进度确实跳过去了。
 * 回退路径（SMTC 无会话）下拖进度也走这里。
 */
async function seek(fraction) {
  const f = Number(fraction);
  if (!Number.isFinite(f) || f < 0 || f > 1) throw new Error('bad fraction: ' + fraction);
  const ch = await getChannel();
  const p = await ch.evaluate(READ_PROGRESS);
  if (!p || !p.rect || p.rect.w <= 0) throw new Error('progress bar unavailable');
  if (!(Number(p.durationMs) > 0)) throw new Error('duration unavailable');
  const target = f * Number(p.durationMs);
  const tol = Math.max(2500, Number(p.durationMs) * 0.05);
  const check = (q) => !!q && q.positionMs >= 0 && Math.abs(q.positionMs - target) <= tol;

  /* 方式一：在进度条组件上派发 pointerdown / pointerup（它是 React Aria 滑块） */
  await ch.evaluate(`(() => {
    const bar = document.querySelector('footer [aria-label="播放进度调节"]') || document.querySelector('footer .slider-default');
    if (!bar) return 'no-bar';
    const r = bar.getBoundingClientRect();
    const x = r.x + r.width * ${f}, y = r.y + r.height / 2;
    const fire = (type) => bar.dispatchEvent(new PointerEvent(type, { bubbles: true, cancelable: true, composed: true, clientX: x, clientY: y, button: 0, buttons: type === 'pointerup' ? 0 : 1, pointerId: 1, pointerType: 'mouse', isPrimary: true }));
    fire('pointerdown');
    fire('pointerup');
    return 'ok';
  })()`);
  await delay(500);
  let after = await ch.evaluate(READ_PROGRESS);
  if (check(after)) { delete after.rect; return after; }

  /* 方式二：直接改隐藏的 range 控件（键盘输入走的是同一个 onChange） */
  await ch.evaluate(`(() => {
    const rng = document.querySelector('footer input[type=range]');
    if (!rng) return 'no-range';
    const dur = Number(rng.max) || 0;
    if (!(dur > 0)) return 'no-dur';
    const setter = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value').set;
    setter.call(rng, String(dur * ${f}));
    rng.dispatchEvent(new Event('input', { bubbles: true }));
    rng.dispatchEvent(new Event('change', { bubbles: true }));
    return 'ok';
  })()`);
  await delay(700);
  after = await ch.evaluate(READ_PROGRESS);
  if (check(after)) { delete after.rect; return after; }

  throw new Error('seek did not take effect (wanted ' + Math.round(target) + 'ms, got ' + (after ? after.positionMs : 'n/a') + ')');
}

/**
 * 读网易云当前播放信息（歌名 / 歌手 / 播放状态 / 进度 / 封面）。
 * 页面里读不到歌名时 hasTrack=false —— 不拿别的字段凑一个假曲目。
 */
async function getPlayback() {
  const ch = await getChannel();
  const st = await ch.evaluate(READ_PLAYER);
  if (!st || st.error) throw new Error((st && st.error) || 'NO_PLAYER');
  const title = String(st.title || '').trim();
  return {
    hasTrack: title.length > 0,
    title,
    artist: String(st.artist || '').trim(),
    status: st.status || 'closed',
    icon: st.icon || '',
    positionMs: Number.isFinite(st.positionMs) ? Math.max(0, Math.round(st.positionMs)) : 0,
    durationMs: Number.isFinite(st.durationMs) ? Math.max(0, Math.round(st.durationMs)) : 0,
    progressText: st.progressText || '',
    artUrl: st.artUrl || '',
  };
}

const PLAYER_ACTIONS = ['play', 'pause', 'toggle', 'next', 'prev', 'stop'];

/**
 * 直接操作网易云页面上的播放控制（回退路径，仅在 SMTC 没有会话时由 server.js 调用）。
 * 注意：播放 / 暂停是同一个按钮，class 会在 cmd-icon-play / cmd-icon-pause 之间互换，
 * 所以每次都重新读页面上的当前图标，不能缓存旧选择器。
 * 已经在目标状态时不点击；点完再读一次确认状态确实变了。
 */
async function control(action) {
  const act = String(action || '').trim();
  if (!PLAYER_ACTIONS.includes(act)) throw new Error('unsupported action: ' + act);
  const ch = await getChannel();
  const st = await ch.evaluate(READ_PLAYER);
  if (!st || st.error) throw new Error((st && st.error) || 'NO_PLAYER');

  const brief = (s) => ({
    title: s ? s.title || '' : '',
    artist: s ? s.artist || '' : '',
    status: s ? s.status || 'closed' : 'closed',
  });

  if (act === 'next' || act === 'prev') {
    const res = await ch.evaluate(act === 'next' ? JS_CLICK_NEXT : JS_CLICK_PREV);
    if (res !== 'clicked') throw new Error(act + ' button unavailable (' + res + ')');
    await delay(550);
    const after = await ch.evaluate(READ_PLAYER).catch(() => null);
    return Object.assign({ action: act, clicked: true }, brief(after));
  }

  const cur = st.status === 'playing' ? 'playing' : (st.status === 'paused' ? 'paused' : 'closed');
  let target;
  if (act === 'toggle') target = cur === 'playing' ? 'paused' : 'playing';
  else if (act === 'stop' || act === 'pause') target = 'paused';
  else target = 'playing'; // play

  if (cur === target) {
    return Object.assign({ action: act, clicked: false, already: true }, brief(st));
  }
  if (!st.iconRect || st.iconRect.w <= 0) throw new Error('play button unavailable');
  const clicked = await ch.evaluate(JS_CLICK_PLAYPAUSE);
  if (clicked !== 'clicked') throw new Error('play button unavailable (' + clicked + ')');
  await delay(450);
  let after = await ch.evaluate(READ_PLAYER).catch(() => null);
  if (!after || after.error || after.status !== target) {
    /* 个别版本状态更新慢半拍，等一会儿再确认一次 */
    await delay(450);
    after = await ch.evaluate(READ_PLAYER).catch(() => null);
  }
  if (!after || after.error || after.status !== target) {
    throw new Error('click did not change playback state (' + (after && after.status ? after.status : 'unknown') + ', wanted ' + target + ')');
  }
  return Object.assign({ action: act, clicked: true }, brief(after));
}

function findClientExe() {
  const candidates = [
    process.env.MR_NETEASE_EXE,
    'D:\\CloudMusic\\cloudmusic.exe',
    'C:\\Program Files\\NetEase\\CloudMusic\\cloudmusic.exe',
    'C:\\Program Files (x86)\\NetEase\\CloudMusic\\cloudmusic.exe',
  ].filter(Boolean);
  for (const p of candidates) {
    try { if (fs.existsSync(p)) return p; } catch {}
  }
  return null;
}

/** 正在运行的网易云可执行文件路径（装在哪都能找到），拿不到返回 null。 */
async function findRunningExe() {
  try {
    const { stdout } = await runPowerShell(
      'Get-Process cloudmusic -ErrorAction SilentlyContinue | ForEach-Object { $_.Path } | Select-Object -First 1',
      8000
    );
    const line = String(stdout || '').split(/\r?\n/).map((s) => s.trim()).find(Boolean);
    if (line && /\.exe$/i.test(line) && fs.existsSync(line)) return line;
  } catch {}
  return null;
}

/** 先问系统里正在跑的进程，再回落到常见安装路径。 */
async function resolveClientExe() {
  return (await findRunningExe()) || findClientExe();
}

/**
 * 正在运行的网易云进程信息（可执行文件 + 启动命令行），没在运行返回 null。
 * 用来判断它是不是已经带着调试端口启动，避免工具启动时把好好的客户端再重启一遍。
 */
async function getRunningClient() {
  try {
    const script =
      "Get-CimInstance Win32_Process -Filter \"Name='cloudmusic.exe'\" -ErrorAction SilentlyContinue " +
      "| Select-Object -First 1 -Property ExecutablePath,CommandLine | ConvertTo-Json -Compress";
    const { stdout } = await runPowerShell(script, 8000);
    if (!stdout) return null;
    const info = JSON.parse(stdout);
    const exe = info && info.ExecutablePath ? String(info.ExecutablePath) : '';
    const commandLine = info && info.CommandLine ? String(info.CommandLine) : '';
    return {
      exe,
      commandLine,
      hasDebugPort: /--remote-debugging-port(=|\s|$)/i.test(commandLine),
    };
  } catch {
    return null;
  }
}

function runPowerShell(script) {
  return new Promise((resolve) => {
    execFile(
      'powershell.exe',
      ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', script],
      { windowsHide: true, timeout: 20000 },
      (err, stdout) => resolve({ err, stdout: String(stdout || '').trim() })
    );
  });
}

/**
 * Restart the desktop client with the debugging port enabled.
 * Only called from an explicit user action.
 */
async function restartWithCdp() {
  if (await isAvailable()) return { ok: true, already: true };
  const exe = await resolveClientExe();
  if (!exe) return { ok: false, error: 'CLIENT_NOT_FOUND' };
  const kill = `Get-Process cloudmusic -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq '${exe.replace(/'/g, "''")}' } | Stop-Process -Force`;
  await runPowerShell(kill);
  await delay(1200);
  try {
    const { spawn } = require('child_process');
    const child = spawn(exe, ['--remote-debugging-port=' + CDP_PORT], {
      detached: true,
      stdio: 'ignore',
      windowsHide: false,
    });
    child.unref();
  } catch (e) {
    return { ok: false, error: 'SPAWN_FAILED: ' + e.message };
  }
  for (let i = 0; i < 20; i++) {
    await delay(700);
    if (await isAvailable()) return { ok: true, launched: true, exe };
  }
  return { ok: false, error: 'CDP_NOT_READY' };
}

module.exports = {
  CDP_PORT,
  MODES,
  MODE_ORDER,
  isAvailable,
  getMode,
  setMode,
  getProgress,
  getPlayback,
  control,
  PLAYER_ACTIONS,
  seek,
  restartWithCdp,
  findClientExe,
  resolveClientExe,
  getRunningClient,
  dropChannel,
};

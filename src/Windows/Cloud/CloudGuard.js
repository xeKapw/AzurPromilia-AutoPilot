// 官网云游戏页面内的输入守卫与坐标投影。由 CloudBrowser 在页面初始化时注入。
// 设计要点：云模式输入守卫（授权令牌 + 事件时间戳核对），按本仓库约定实现：
//   - 只有一个入口 window.__apapCloud，方法名与 C# 侧一一对应；
//   - CDP 派发的派发时间戳 = 令牌（秒），页面按 performance.timeOrigin + event.timeStamp 核对 ±25ms；
//   - 除被授权的事件外，页面里所有键鼠事件一律拦下，避免误触官网按钮/登录框。
(() => {
  'use strict';
  const ORIGIN = 'https://azurpromilia.manjuu.com';
  const PLAY_PATH = /^\/cloudgame\/play\/?$/;
  const LOBBY_PATH = /^\/cloudgame\/?$/;
  const GAME_SIZE = [1920, 1080];
  const TOLERANCE_MS = 25;

  const now = () => performance.now();

  // 令牌必须远大于真实时间，且每次授权不同：页面收到的事件时间戳与令牌比对，差值在容差内才放行。
  const freshStamp = () => {
    const [a, b] = crypto.getRandomValues(new Uint32Array(2));
    return 4102444800 + a + (b % 1000) / 1000;
  };

  let stamp = freshStamp();
  let sequence = stamp;
  let lastSurface = null;
  let focusLost = true;
  let readyAt = 0;
  let focusNoticeAt = -1000;
  const grants = new Map();   // 槽位 -> 授权
  const pressed = new Map();  // 控件 -> 最近一次确认按下
  const clearTimer = g => {
    if (g && g.timer) clearTimeout(g.timer);
    if (g) g.timer = null;
  };

  let reason = '';
  function missing(code) {
    reason = code;
    return null;
  }

  function measure(el) {
    const isVideo = el.tagName === 'VIDEO';
    const sourceW = isVideo ? el.videoWidth : el.width;
    const sourceH = isVideo ? el.videoHeight : el.height;
    let { x, y, width, height } = el.getBoundingClientRect();
    if (getComputedStyle(el).objectFit === 'contain') {
      const ratio = sourceW && sourceH ? sourceW / sourceH : GAME_SIZE[0] / GAME_SIZE[1];
      const fittedW = Math.min(width, height * ratio);
      x += (width - fittedW) / 2;
      y += (height - fittedW / ratio) / 2;
      width = fittedW;
      height = fittedW / ratio;
    }
    if (width < 16 || height < 9) return missing('size');
    if (Math.abs(width / height - GAME_SIZE[0] / GAME_SIZE[1]) > 0.025) return missing('aspect');
    // Fractional WPF scaling can round the viewport and its contents in opposite directions.
    const pixel = 1 / Math.max(1, devicePixelRatio);
    if (x < -pixel || y < -pixel || x + width > innerWidth + pixel || y + height > innerHeight + pixel)
      return missing('outside');
    return { x, y, width, height };
  }

  function surface() {
    if (window !== top || location.origin !== ORIGIN || !PLAY_PATH.test(location.pathname)) return null;
    const host = document.getElementById('gameVideo');
    const el = host && host.querySelector('video#WelinkGameVideo,canvas#WelinkGameVideo');
    if (!el) return missing('element');
    const isVideo = el.tagName === 'VIDEO';
    if (isVideo && el.readyState < 2) return missing('source');
    if (isVideo && el.paused) return missing('paused');
    const waitW = isVideo ? el.videoWidth : el.width;
    const waitH = isVideo ? el.videoHeight : el.height;
    if (!waitW || !waitH) return missing('source');
    if (Math.abs(waitW / waitH - GAME_SIZE[0] / GAME_SIZE[1]) > 0.025) return missing('sourceAspect');
    const rect = measure(el);
    if (!rect) return null;
    const centre = document.elementFromPoint(rect.x + rect.width / 2, rect.y + rect.height / 2);
    if (!centre || !host.contains(centre)) return missing('occluded');
    reason = '';
    return { el, host, ...rect };
  }

  function currentSurface() {
    const s = surface();
    if (!s) return null;
    if (!lastSurface || s.el !== lastSurface.el || s.host !== lastSurface.host) {
      // 画面元素替换后旧授权立即失效，但原按下记录保留到 C# 补发受信抬起。
      if (lastSurface) {
        stamp = freshStamp();
        grants.clear();
        for (const press of pressed.values()) {
          clearTimer(press);
          press.detached = true;
          press.expired = true;
        }
      }
      focusLost = true;
      readyAt = now() + 1500;
    }
    lastSurface = s;
    return s;
  }

  function notifyFocusLost() {
    focusLost = true;
    const at = now();
    if (at - focusNoticeAt < 250) return;
    focusNoticeAt = at;
    try { console.debug('__apapCloudFocusLost__'); } catch (_) { }
    try { window.chrome?.webview?.postMessage({ event: 'cloudFocusLost' }); } catch (_) { }
  }

  // Welink 的键盘门控：窗口失焦或鼠标离开游戏区后，keydown 会被忽略，
  // 只能靠再次 focus / mousemove 到游戏区来恢复。
  addEventListener('blur', e => {
    if (e.target === window || (lastSurface && (e.target === lastSurface.el || e.target === lastSurface.host)))
      notifyFocusLost();
  }, true);
  addEventListener('mouseleave', e => {
    if (lastSurface && (e.target === lastSurface.el || e.target === lastSurface.host))
      notifyFocusLost();
  }, true);
  document.addEventListener('focusin', e => {
    if (!lastSurface || !pressed.size) return;
    if (editable(e.target) || !insideGame(lastSurface.host, e.target)) notifyFocusLost();
  }, true);
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'hidden' && pressed.size) notifyFocusLost();
  }, true);

  const editable = el => !!(el && el.closest && el.closest('input,textarea,[contenteditable],iframe'));
  const insideGame = (host, el) => !!el && !editable(el) && !el.closest('button,a[href]') &&
    (el === document.body || el === document.documentElement || host.contains(el));

  // 把键盘焦点送回游戏元素；按住键期间绝不 blur（Welink 会在 blur 时清掉按住状态）。
  function keyboardFocus(s) {
    const active = document.activeElement;
    const movable = active === document.body || active === document.documentElement ||
      (active && s.host.contains(active) && insideGame(s.host, active));
    if (!movable) return active;                 // 焦点在登录框等控件上：不抢
    const settled = now() >= readyAt;
    if (active === s.el && !focusLost && settled) return active;
    if (pressed.size) {
      if (active === s.el) {
        s.el.dispatchEvent(new FocusEvent('focus'));
        if (settled) focusLost = false;
      }
      return active;
    }
    if (!insideGame(s.host, s.el)) return null;
    if (!s.el.hasAttribute('tabindex')) s.el.setAttribute('tabindex', '-1');
    if (active === s.el) s.el.blur();
    s.el.focus({ preventScroll: true });
    const after = currentSurface();
    if (!after || after.host !== s.host || after.el !== s.el || document.activeElement !== s.el) return null;
    if (settled) focusLost = false;
    return s.el;
  }

  const project = (rect, px, py) => [rect.x + rect.width * px / GAME_SIZE[0], rect.y + rect.height * py / GAME_SIZE[1]];
  const sameSurface = g => location.pathname === g.path &&
    document.getElementById('gameVideo') === g.host &&
    g.host.querySelector('video#WelinkGameVideo,canvas#WelinkGameVideo') === g.el;

  const slot = (action, id) => {
    if (action === 'up') return 'up:' + id;
    if (id.startsWith('key:')) return id;
    return 'mouse';          // move / wheel / 鼠标按下共用鼠标槽位
  };
  const modifiersOf = (add, remove) => {
    let mask = 0;
    for (const id of [...pressed.keys(), add]) {
      if (!id || id === remove) continue;
      if (pressed.get(id)?.detached) continue;
      if (/^key:Control(Left|Right)$/.test(id)) mask |= 2;
      if (/^key:Alt(Left|Right)$/.test(id)) mask |= 1;
      if (/^key:Shift(Left|Right)$/.test(id)) mask |= 8;
    }
    return mask;
  };
  const buttonsOf = (add, remove) => {
    let mask = 0;
    for (const [id, bit] of [['mouse:left', 1], ['mouse:right', 2], ['mouse:middle', 4]])
      if (id !== remove && (id === add || (pressed.has(id) && !pressed.get(id).detached))) mask |= bit;
    return mask;
  };

  // 面向 C# 侧的授权记录：每次授权拿到一个令牌（同时也是 CDP 派发时间戳），
  // 只有时间戳匹配该令牌且来源、修饰键、坐标都对得上的那一个事件才放行。
  function grant(action, id, extra, pageX, pageY) {
    const token = ++sequence;
    // ...extra 里带着被「抬起」的那条按下记录（含它自己的 token），放在前面，否则会把本次授权令牌覆盖掉，
    // 页面回执 received('up', id, token) 就会永远对不上而返回 null。
    const rec = { ...extra, token, action, id, result: null, notify: null };
    grants.set(slot(action, id), rec);
    const add = action === 'down' ? id : null, remove = action === 'up' ? id : null;
    return {
      stamp, token, x: pageX, y: pageY,
      held: pressed.get(id) ? pressed.get(id).token : null,
      modifiers: modifiersOf(add, remove),
      buttons: buttonsOf(add, remove),
    };
  }

  let frameCanvas;
  Object.defineProperty(window, '__apapCloud', { value: {
    async videoFrame(quality) {
      const s = currentSurface();
      if (!s || now() < readyAt) return null;
      if (s.el.tagName !== 'VIDEO') return false;
      try {
        const canvas = frameCanvas ??= document.createElement('canvas');
        const width = Math.min(GAME_SIZE[0], s.el.videoWidth);
        const height = Math.min(GAME_SIZE[1], s.el.videoHeight);
        if (canvas.width !== width || canvas.height !== height) {
          canvas.width = width;
          canvas.height = height;
        }
        canvas.getContext('2d', { alpha: false }).drawImage(s.el, 0, 0, width, height);
        const blob = await new Promise(resolve => canvas.toBlob(resolve, 'image/jpeg', quality / 100));
        if (!blob) return false;
        return await new Promise(resolve => {
          const reader = new FileReader();
          reader.onload = () => resolve(reader.result.split(',')[1]);
          reader.onerror = () => resolve(false);
          reader.readAsDataURL(blob);
        });
      } catch { return false; }
    },

    surfaceIssue() {
      const el = document.querySelector('#gameVideo #WelinkGameVideo');
      const rect = el?.getBoundingClientRect();
      return { reason: reason || 'settling', width: innerWidth, height: innerHeight,
        viewW: Math.round(rect?.width || 0), viewH: Math.round(rect?.height || 0),
        sourceW: el?.videoWidth ?? el?.width ?? 0, sourceH: el?.videoHeight ?? el?.height ?? 0 };
    },

    surface() {
      const s = currentSurface();
      if (!s || now() < readyAt) return null;
      let quality;
      try { quality = s.el.getVideoPlaybackQuality?.(); } catch { /* optional telemetry */ }
      return { stamp, x: s.x, y: s.y, width: s.width, height: s.height,
        total: quality?.totalVideoFrames, dropped: quality?.droppedVideoFrames,
        videoWidth: s.el.tagName === 'VIDEO' ? s.el.videoWidth : s.el.width,
        videoHeight: s.el.tagName === 'VIDEO' ? s.el.videoHeight : s.el.height };
    },

    arm(action, id, px, py, untilMs) {
      const s = currentSurface();
      if (!s || now() < readyAt) return null;
      const key = id.startsWith('key:');
      const focus = key && action === 'down' ? keyboardFocus(s) : document.activeElement;
      const [x, y] = project(s, px, py);
      const target = key ? focus : document.elementFromPoint(x, y);
      if (!target || editable(target)) return null;
      if (key ? !insideGame(s.host, target) : !s.host.contains(target)) return null;
      if (action === 'move' && [...pressed.values()].some(g => g.id.startsWith('mouse:') &&
        (!sameSurface(g) || !focusSafe(g) || !dragTarget(g.host, g.target, target)))) return null;
      return grant(action, id,
        { el: s.el, host: s.host, focus, target, path: location.pathname, px, py, until: untilMs }, x, y);
    },

    renewKey(id, surfaceStamp, owner, until) {
      const g = pressed.get(id);
      const at = Date.now();
      if (!g || !id.startsWith('key:') || g.token !== owner || stamp !== surfaceStamp ||
          grants.get(slot('down', id)) !== g || g.expired || g.detached || !g.timer ||
          !(g.until > at) || !Number.isFinite(until) || until <= at || until > at + 2000 ||
          !sameSurface(g) || !focusSafe(g) || !currentSurface()) return false;
      scheduleExpiry(g, until);
      return true;
    },

    releaseState(id, surfaceStamp, owner, px, py) {
      const current = currentSurface();
      const pending = grants.get(slot('down', id));
      const g = pressed.get(id);
      if (pending && pending.id === id && pending.action === 'down' && (pending.token === owner || (g && g.token === owner)))
        grants.delete(slot('down', id));
      const owns = !!g && g.token === owner;
      const key = id.startsWith('key:');
      const live = owns && !g.detached && sameSurface(g);
      const s = live ? { el: g.el, host: g.host } : current;
      if (!key) {
        const el = s?.el || (owns && g.target.isConnected ? g.el : null);
        const r = el && measure(el);
        if (!r) return 'wait';
        const [x, y] = project(r, px, py);
        return grant('up', id, {
          ...(owns ? g : {}), owner, force: true, px, py,
          releaseEl: el, releaseHost: s?.host || (owns ? g.host : null),
          releaseTarget: owns && g.target && s?.host?.contains(g.target) ? g.target : el,
        }, x, y);
      }
      return grant('up', id, {
        ...(owns ? g : {}), owner, force: true, px: 0, py: 0,
        releaseEl: s?.el || (owns ? g.el : null),
        releaseHost: s?.host || (owns ? g.host : null),
        releaseTarget: owns ? g.focus || g.target : document.activeElement,
      }, 0, 0);
    },

    cancelGrant(token) {
      let removed = false;
      for (const [key, g] of grants) {
        if (g.token === token) {
          grants.delete(key);
          removed = true;
        }
      }
      return removed;
    },

    received(action, id, token) {
      const g = grants.get(slot(action, id));
      if (!g || g.token !== token || g.action !== action) return Promise.resolve(null);
      if (g.result !== null) return Promise.resolve(g.result);
      return new Promise(resolve => {
        const timer = setTimeout(() => {
          if (g.result === null && grants.get(slot(action, id)) === g) grants.delete(slot(action, id));
          resolve(g.result);
        }, 450);
        g.notify = () => { clearTimeout(timer); resolve(g.result); };
      });
    },
  }});

  function focusSafe(g) {
    const active = document.activeElement;
    if (editable(active)) return false;
    return active === g.focus || insideGame(g.host, active) || active === g.target;
  }
  const dragTarget = (host, target, hit) => !!hit && host.contains(hit) && target.contains(hit) && !editable(hit);
  const atPoint = (r, g, e) => {
    if (!r) return false;
    const [x, y] = project(r, g.px, g.py);
    return Math.abs(e.clientX - x) <= 1 && Math.abs(e.clientY - y) <= 1;
  };

  const PRIMARY = { down: ['keydown', 'mousedown'], up: ['keyup', 'mouseup'], move: ['mousemove'], wheel: ['wheel'] };

  function expiryRelease(g) {
    if (pressed.get(g.id) !== g) return;
    g.expired = true;
    grants.delete(slot('down', g.id));
    const target = g.focus || g.target || g.el;
    if (!target) return;
    if (g.id.startsWith('key:')) {
      const event = new KeyboardEvent('keyup', {
        key: g.domKey || '', code: g.domCode || '', bubbles: true, cancelable: true,
        altKey: !!(g.modifiers & 1), ctrlKey: !!(g.modifiers & 2), shiftKey: !!(g.modifiers & 8),
      });
      try {
        Object.defineProperty(event, 'keyCode', { get: () => g.virtualKeyCode || 0 });
        Object.defineProperty(event, 'which', { get: () => g.virtualKeyCode || 0 });
      } catch (_) { }
      target.dispatchEvent(event);
    } else {
      target.dispatchEvent(new MouseEvent('mouseup', {
        bubbles: true, cancelable: true, clientX: g.clientX || 0, clientY: g.clientY || 0,
        button: g.button || 0, buttons: 0,
        altKey: !!(g.modifiers & 1), ctrlKey: !!(g.modifiers & 2), shiftKey: !!(g.modifiers & 8),
      }));
    }
  }

  function rememberDown(g, event) {
    if (pressed.has(g.id)) return;
    g.domKey = event.key;
    g.domCode = event.code;
    g.virtualKeyCode = event.keyCode;
    g.button = event.button;
    g.clientX = event.clientX;
    g.clientY = event.clientY;
    pressed.set(g.id, g);
    if (g.until != null) scheduleExpiry(g, g.until);
  }

  // Arm the replacement before removing the former release deadline.
  function scheduleExpiry(g, until) {
    const next = setTimeout(() => {
      if (g.timer !== next) return;
      g.timer = null;
      expiryRelease(g);
    }, Math.max(0, until - Date.now()));
    clearTimer(g);
    g.until = until;
    g.timer = next;
  }

  function guard(e) {
    if (!e.isTrusted) return;
    if (e.timeStamp < now() + 30000) {
      if (pressed.size) notifyFocusLost();
      return;
    }
    const eventTime = performance.timeOrigin + e.timeStamp;
    const s = currentSurface();
    let g = null;
    for (const v of grants.values()) if (Math.abs(eventTime - v.token * 1000) < TOLERANCE_MS) { g = v; break; }
    const key = e instanceof KeyboardEvent;
    let allowed = false;
    if (g) {
      if (g.action === 'up') {
        const releaseEl = g.releaseEl || g.el;
        if (key) allowed = g.id === 'key:' + e.code && (g.force || sameSurface(g));
        else allowed = atPoint(measure(releaseEl), g, e) && (g.force || sameSurface(g)) &&
          (!g.releaseHost || g.releaseHost.contains(e.target)) &&
          (!g.releaseTarget || g.releaseTarget === e.target ||
            !!(g.releaseTarget.contains && g.releaseTarget.contains(e.target)));
        const currentPress = pressed.get(g.id);
        if (e.type === 'keyup' || e.type === 'pointerup' || e.type === 'mouseup')
          allowed = allowed && (!currentPress ? !!g.force :
            currentPress.token === g.owner || (g.releaseStarted && currentPress.token === g.owner));
      } else {
        allowed = !!s && s.el === g.el && e.composedPath().includes(g.target) && (key
          ? g.id === 'key:' + e.code && g.focus === document.activeElement && insideGame(s.host, e.target)
          : atPoint(s, g, e) && g.target === document.elementFromPoint(e.clientX, e.clientY));
        if (allowed && g.action === 'move')
          allowed = [...pressed.values()].every(p => !p.id.startsWith('mouse:') || (focusSafe(p) && dragTarget(p.host, p.target, e.target)));
      }
      const mask = (e.altKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.shiftKey ? 8 : 0);
      const add = g.action === 'down' ? g.id : null, remove = g.action === 'up' ? g.id : null;
      if (g.action === 'down' && g.until != null && Date.now() >= g.until) allowed = false;
      allowed = allowed && mask === modifiersOf(add, remove);
      if (!key && (g.action === 'down' || g.action === 'up') && /(?:down|up)$/.test(e.type))
        allowed = allowed && g.id === 'mouse:' + ['left', 'middle', 'right'][e.button];
      if (!key && PRIMARY[g.action].includes(e.type))
        allowed = allowed && e.buttons === buttonsOf(add, remove);
      if (allowed && g.action === 'down') rememberDown(g, e);
      if (allowed && g.action === 'up' && (e.type === 'keyup' || e.type === 'pointerup' || e.type === 'mouseup')) {
        g.releaseStarted = true;
        if (e.type !== 'pointerup') {
          clearTimer(pressed.get(g.id));
          pressed.delete(g.id);
        } else {
          setTimeout(() => {
            if (pressed.get(g.id)?.token === g.owner) {
              clearTimer(pressed.get(g.id));
              pressed.delete(g.id);
            }
          }, 300);
        }
        g.result = true;
        setTimeout(() => grants.delete(slot('up', g.id)), 500);
      }
      if (PRIMARY[g.action].includes(e.type)) {
        if (allowed && g.action === 'up') {
          clearTimer(pressed.get(g.id));
          pressed.delete(g.id);
        }
        g.result = !!allowed;
        if (g.notify) g.notify();
      }
    }
    if (allowed) {
      Object.defineProperty(e, 'timeStamp', { value: now() });
      return;
    }
    e.preventDefault();
    e.stopImmediatePropagation();
  }

  for (const type of ['keydown', 'keypress', 'keyup', 'pointerdown', 'pointerup', 'pointermove',
    'pointerover', 'pointerout', 'pointerenter', 'pointerleave', 'mousedown', 'mouseup', 'mousemove',
    'mouseover', 'mouseout', 'mouseenter', 'mouseleave', 'wheel', 'click', 'auxclick', 'dblclick', 'contextmenu'])
    window.addEventListener(type, guard, { capture: true, passive: false });
})();

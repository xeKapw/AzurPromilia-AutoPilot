// 官网大厅/串流页的状态探针。由 CloudBrowser 注入，C# 侧通过 __apapCloudState({action, phase}) 调用：
//   action 为空或 "probe"          → 只返回当前阶段，不改页面
//   action "lobby"  + phase 匹配   → 在串流页遇到 ended/error 时回大厅（/cloudgame）
//   action "reload" + phase 匹配   → 刷新（登录/排队阶段不刷）
//   action "enter"  + phase 匹配   → 点击「继续游戏」/「开始游戏」
// 阶段取值：play | lobby | resume | start | login | queue | error | ended | outside
// 返回值：阶段名，或执行动作后的 "navigating" / "reloading" / "entering"。
// 依据实测页面可见文案整理判据，按本仓库约定实现；官网改版时只需改这一个文件。
(() => {
  'use strict';
  const ORIGIN = 'https://azurpromilia.manjuu.com';
  const LOGIN_HINTS = ['获取验证码', '验证码登录', '扫码登录', '账号登录'];
  const LOBBY_LOGIN = ['登录', '立即登录', '登录/注册'];
  const QUEUE = /正在排队|排队中|退出排队|前方.{0,12}\d+\s*人/;
  const FAILED = /初始化失败|网络重连失败|串流连接失败|游戏启动失败/;
  // 「退出游戏」在正常串流里也是菜单项，这里只认结果文案或 1020 错误码。
  const ENDED = /游戏(?:已|异常)?退出(?:了|成功)?(?:$|[，。！？（(：:\s])|游戏已结束|串流已结束|其他设备.{0,18}(?:登录|连接)|(?:错误码|错误代码|返回码|code)\s*[:：]?\s*1020\b/i;
  const ENDED_ONLY = /^\s*[（(]?1020[)）]?\s*$/;

  // The player may finish resizing after the native view has been restored.
  // Retry layout once, only if a real resize left the game visibly out of bounds.
  let resizeTimer;
  window.addEventListener('resize', event => {
    if (!event.isTrusted || window !== top || location.origin !== ORIGIN) return;
    clearTimeout(resizeTimer);
    resizeTimer = setTimeout(() => {
      if (location.pathname.replace(/\/$/, '') !== '/cloudgame/play') return;
      const r = document.querySelector('#gameVideo #WelinkGameVideo')?.getBoundingClientRect();
      if (r && (r.x < -1 || r.y < -1 || r.right > innerWidth + 1 || r.bottom > innerHeight + 1))
        window.dispatchEvent(new Event('resize'));
    }, 300);
  });

  function surfaceReady() {
    const api = window.__apapCloud;
    if (!api || typeof api.surface !== 'function') return false;
    const s = api.surface();
    return !!s && s.width >= 16 && s.height >= 9 &&
      Math.abs(s.width / s.height - 16 / 9) <= 0.025;
  }

  function probe() {
    if (window !== top || location.origin !== ORIGIN) return { phase: 'outside' };
    const path = location.pathname.replace(/\/$/, '');
    if (path !== '/cloudgame' && path !== '/cloudgame/play') return { phase: 'outside' };

    const visible = el => el.getClientRects().length > 0 && getComputedStyle(el).visibility === 'visible';
    const nodes = [...document.querySelectorAll('button,[role=button],a,span,p,div,h1,h2,h3,label')]
      .filter(el => el.childElementCount < 2 && !el.closest('[contenteditable=true]') && visible(el) && !el.disabled);
    const texts = nodes.map(el => (el.innerText || '').trim());
    const control = name => nodes[texts.indexOf(name)];

    const loginForm = [...document.querySelectorAll('input[type=password],input[type=tel],input[autocomplete=one-time-code]')]
      .some(el => !el.closest('#gameVideo') && visible(el)) || LOGIN_HINTS.some(control);
    const queued = texts.some(t => t.length < 120 && QUEUE.test(t));
    const failed = texts.some(t => t.length < 160 && FAILED.test(t));
    const ended = texts.some(t => t.length < 240 && (ENDED.test(t) || ENDED_ONLY.test(t)));

    let phase = path === '/cloudgame/play' ? (surfaceReady() ? 'play' : 'loading') : 'lobby';
    if (loginForm) phase = 'login';
    else if (queued) phase = 'queue';
    else if (ended) phase = 'ended';
    else if (failed) phase = 'error';
    else if (path === '/cloudgame') {
      if (control('继续游戏')) phase = 'resume';
      else if (control('开始游戏')) phase = 'start';
      else if (LOBBY_LOGIN.some(control)) phase = 'login';
    }
    return { phase, path, control };
  }

  Object.defineProperty(window, '__apapCloudState', { value: request => {
    const found = probe();
    const phase = found.phase;
    if (request?.action === 'inspect') {
      if (phase !== 'loading') return { phase };
      return { phase, ...(window.__apapCloud?.surfaceIssue?.() ?? { reason: 'guard' }) };
    }
    if (!request || !request.action || request.action === 'probe') return phase;
    // 只有调用方刚刚观测到的阶段与当前一致才动手，避免用过期的观测点按钮。
    if (request.phase !== phase) return phase;
    if (request.action === 'resize' && phase === 'loading' && found.path === '/cloudgame/play') {
      window.dispatchEvent(new Event('resize'));
      return phase;
    }
    if (request.action === 'lobby' && found.path === '/cloudgame/play' && (phase === 'ended' || phase === 'error')) {
      location.assign('/cloudgame');
      return 'navigating';
    }
    if (request.action === 'reload' && phase !== 'login' && phase !== 'queue' && phase !== 'loading') {
      location.reload();
      return 'reloading';
    }
    if (request.action === 'enter' && (phase === 'resume' || phase === 'start')) {
      found.control(phase === 'resume' ? '继续游戏' : '开始游戏').click();
      return 'entering';
    }
    return phase;
  }});
})();

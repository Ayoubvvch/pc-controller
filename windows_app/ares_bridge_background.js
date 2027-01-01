// Ares Local Browser Bridge — MV3 Service Worker v1.2.6
// Connects strictly to ws://127.0.0.1:47825 using your local token from config.js.
importScripts('config.js');

const WS_PORT = (self.ARES_CONFIG && self.ARES_CONFIG.wsPort) || 47825;
const TOKEN = (self.ARES_CONFIG && self.ARES_CONFIG.token) || '';

let ws = null;
let keepAliveTimer = null;
let reconnectTimer = null;
let enabled = true;
let connected = false;
let lastStatus = 'Waiting for bridge...';

chrome.storage.local.get({ enabled: true }, res => {
  enabled = res.enabled !== false;
  if (enabled) connect();
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area === 'local' && changes.enabled) {
    enabled = changes.enabled.newValue !== false;
    if (enabled) {
      connect();
    } else {
      disconnect();
      setState(false, 'Paused by user');
    }
  }
});

chrome.alarms.create('ares-reconnect', { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name === 'ares-reconnect' && enabled && (!ws || ws.readyState === WebSocket.CLOSED)) {
    connect();
  }
});

function setState(isConn, text) {
  connected = isConn;
  lastStatus = text;
  chrome.storage.local.set({ connected: isConn, lastStatus: text }).catch(() => {});
  chrome.action.setBadgeText({ text: isConn ? 'ON' : '' }).catch(() => {});
  chrome.action.setBadgeBackgroundColor({ color: isConn ? '#16a34a' : '#64748b' }).catch(() => {});
}

function disconnect() {
  if (keepAliveTimer) { clearInterval(keepAliveTimer); keepAliveTimer = null; }
  if (reconnectTimer) { clearTimeout(reconnectTimer); reconnectTimer = null; }
  if (ws) {
    try { ws.close(); } catch {}
    ws = null;
  }
}

function scheduleReconnect(ms = 1800) {
  if (!enabled || reconnectTimer) return;
  reconnectTimer = setTimeout(() => {
    reconnectTimer = null;
    connect();
  }, ms);
}

function connect() {
  if (!enabled || !TOKEN) return;
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;

  try {
    ws = new WebSocket(`ws://127.0.0.1:${WS_PORT}/?token=${encodeURIComponent(TOKEN)}`);
  } catch (err) {
    setState(false, `Connect error: ${err.message}`);
    scheduleReconnect(2000);
    return;
  }

  ws.onopen = () => {
    setState(true, 'Connected to local bridge');
    ws.send(JSON.stringify({ type: 'hello', version: '1.2.6' }));
    if (keepAliveTimer) clearInterval(keepAliveTimer);
    keepAliveTimer = setInterval(() => {
      if (ws && ws.readyState === WebSocket.OPEN) {
        try { ws.send(JSON.stringify({ type: 'ping' })); } catch {}
      }
    }, 18000);
  };

  ws.onmessage = async ev => {
    let msg;
    try { msg = JSON.parse(ev.data); } catch { return; }
    if (!msg.id || !msg.cmd) return;
    try {
      const result = await handleCommand(msg);
      ws.send(JSON.stringify({ id: msg.id, ok: true, result }));
    } catch (err) {
      ws.send(JSON.stringify({ id: msg.id, ok: false, error: String(err && err.message || err) }));
    }
  };

  ws.onclose = () => {
    if (keepAliveTimer) { clearInterval(keepAliveTimer); keepAliveTimer = null; }
    ws = null;
    setState(false, enabled ? 'Waiting for local bridge...' : 'Paused by user');
    scheduleReconnect(1800);
  };

  ws.onerror = () => {
    try { ws && ws.close(); } catch {}
  };
}

async function resolveTab(tabQuery, tabId) {
  if (tabId) {
    return await chrome.tabs.get(Number(tabId));
  }
  const tabs = await chrome.tabs.query({});
  if (!tabs.length) throw new Error('No open Chrome tabs');
  if (tabQuery) {
    const ql = String(tabQuery).toLowerCase();
    const match = tabs.find(t =>
      String(t.id) === String(tabQuery) ||
      (t.url || '').toLowerCase().includes(ql) ||
      (t.title || '').toLowerCase().includes(ql)
    );
    if (match) return match;
  }
  const active = tabs.find(t => t.active && t.lastFocusedWindow) || tabs.find(t => t.active) || tabs[0];
  return active;
}

async function execInTab(tabId, func, args = []) {
  const results = await chrome.scripting.executeScript({
    target: { tabId },
    func,
    args
  });
  return results && results[0] ? results[0].result : null;
}

const TIKTOK_MINI_CSS = `
/* PC Controller v6.2.1 — Clean Edge-to-Edge TikTok Phone Mini Mode */
html, body {
  overflow: hidden !important;
  background: #000 !important;
  margin: 0 !important;
  padding: 0 !important;
}
header,
[data-e2e="nav-bar"],
[class*="DivHeaderContainer"],
[class*="DivSideNavContainer"],
[class*="DivLeftSidebar"],
[data-e2e="left-sidebar"],
footer,
[class*="DivPromotionBanner"],
[class*="DivDownloadApp"],
[data-e2e="download-app"],
[class*="DivCookieBanner"] {
  display: none !important;
}
/* Browse modal video fullscreen inside mini popup */
[class*="DivBrowserModeContainer"] {
  position: fixed !important;
  inset: 0 !important;
  width: 100vw !important;
  height: 100vh !important;
  z-index: 2147483000 !important;
  background: #000 !important;
  margin: 0 !important;
  padding: 0 !important;
  display: flex !important;
  flex-direction: row !important;
}
[class*="DivBrowserModeContainer"] [class*="DivContentContainer"] {
  display: none !important;
  width: 0 !important;
  min-width: 0 !important;
  max-width: 0 !important;
  overflow: hidden !important;
}
[class*="DivBrowserModeContainer"] [class*="DivVideoContainer"] {
  position: fixed !important;
  inset: 0 !important;
  width: 100vw !important;
  height: 100vh !important;
  min-width: 100vw !important;
  max-width: 100vw !important;
  max-height: 100vh !important;
  flex: 1 1 100% !important;
  background: #000 !important;
  padding: 0 !important;
  margin: 0 !important;
}
[class*="DivBrowserModeContainer"] [class*="DivSearchFormContainer"],
[class*="DivBrowserModeContainer"] [class*="DivSearchBar"],
[class*="DivBrowserModeContainer"] form[action*="search"],
[class*="DivBrowserModeContainer"] [data-e2e="browse-ellipsis"],
[class*="DivBrowserModeContainer"] [data-e2e="browse-video-more"],
[class*="DivBrowserModeContainer"] [class*="DivBlurBackground"] {
  opacity: 0 !important;
  pointer-events: none !important;
}
[class*="DivBrowserModeContainer"] [class*="DivVideoContainer"] video {
  object-fit: contain !important;
  width: 100vw !important;
  height: 100vh !important;
  max-width: 100vw !important;
  max-height: 100vh !important;
  background: #000 !important;
}
[data-e2e="browse-close"],
[data-e2e="arrow-left"],
[data-e2e="arrow-right"] {
  opacity: 0.14 !important;
  transition: opacity 0.2s ease !important;
  z-index: 2147483600 !important;
}
[data-e2e="browse-close"]:hover,
[data-e2e="arrow-left"]:hover,
[data-e2e="arrow-right"]:hover {
  opacity: 0.95 !important;
}
[data-e2e="browse-sound"],
[class*="DivVoiceControlContainer"] {
  opacity: 0.25 !important;
  transition: opacity 0.2s ease !important;
  z-index: 2147483600 !important;
}
[class*="DivBrowserModeContainer"] [class*="DivSearchFormContainer"]:hover,
[class*="DivBrowserModeContainer"] [data-e2e="browse-ellipsis"]:hover {
  opacity: 0.9 !important;
  pointer-events: auto !important;
}
[data-e2e="browse-sound"]:hover,
[class*="DivVoiceControlContainer"]:hover {
  opacity: 1 !important;
}
`;

async function handleCommand(msg) {
  const cmd = msg.cmd;

  if (cmd === 'tabs') {
    const tabs = await chrome.tabs.query({});
    return {
      count: tabs.length,
      tabs: tabs.map(t => ({
        id: t.id,
        windowId: t.windowId,
        active: !!t.active,
        audible: !!t.audible,
        title: t.title || '',
        url: t.url || ''
      }))
    };
  }

  if (cmd === 'popup_open') {
    const url = String(msg.url || 'https://www.tiktok.com/');
    const opts = {
      url,
      type: 'popup',
      focused: msg.focused !== false
    };
    if (msg.width) opts.width = Number(msg.width);
    if (msg.height) opts.height = Number(msg.height);
    if (typeof msg.left === 'number') opts.left = Math.round(msg.left);
    if (typeof msg.top === 'number') opts.top = Math.round(msg.top);
    const win = await chrome.windows.create(opts);
    const tab = (win.tabs && win.tabs[0]) ? win.tabs[0] : null;
    return {
      windowId: win.id,
      tabId: tab ? tab.id : null,
      url: (tab && (tab.pendingUrl || tab.url)) || url
    };
  }

  if (cmd === 'window_update') {
    const winId = Number(msg.windowId);
    if (!winId) throw new Error('Missing windowId');
    const opts = {};
    if (msg.width) opts.width = Number(msg.width);
    if (msg.height) opts.height = Number(msg.height);
    if (typeof msg.left === 'number') opts.left = Math.round(msg.left);
    if (typeof msg.top === 'number') opts.top = Math.round(msg.top);
    if (typeof msg.focused === 'boolean') opts.focused = msg.focused;
    if (msg.state) opts.state = String(msg.state);
    const win = await chrome.windows.update(winId, opts);
    return { windowId: win.id, state: win.state, width: win.width, height: win.height };
  }

  if (cmd === 'window_close') {
    const winId = Number(msg.windowId);
    if (!winId) throw new Error('Missing windowId');
    await chrome.windows.remove(winId);
    return { closed: true, windowId: winId };
  }

  if (cmd === 'tab_reload') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    await chrome.tabs.reload(tab.id);
    return { reloaded: true, tabId: tab.id };
  }

  if (cmd === 'open') {
    const url = msg.url;
    if (!url) throw new Error('Missing url');
    if (msg.newTab) {
      const t = await chrome.tabs.create({ url, active: msg.active !== false });
      return { id: t.id, windowId: t.windowId, url: t.pendingUrl || t.url || url };
    }
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const updated = await chrome.tabs.update(tab.id, { url, active: msg.active !== false });
    if (msg.focus !== false) await chrome.windows.update(updated.windowId, { focused: true }).catch(() => {});
    return { id: updated.id, windowId: updated.windowId, url };
  }

  if (cmd === 'focus') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    await chrome.windows.update(tab.windowId, { focused: true }).catch(() => {});
    await chrome.tabs.update(tab.id, { active: true });
    return { id: tab.id, windowId: tab.windowId, title: tab.title, url: tab.url };
  }

  if (cmd === 'close') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    await chrome.tabs.remove(tab.id);
    return { closed: tab.id, title: tab.title };
  }

  if (cmd === 'tiktok_probe') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      const url = location.href || '';
      const path = location.pathname || '';
      const rs = document.readyState || 'loading';
      let navProf = document.querySelector('a[data-e2e="nav-profile"]');
      if (!navProf) {
        const links = document.querySelectorAll('a[href^="/@"]');
        for (const a of links) {
          const tx = (a.innerText || a.getAttribute('aria-label') || '').trim().toLowerCase();
          if (tx === 'profile' || tx === 'الملف الشخصي' || tx === 'profil') {
            navProf = a;
            break;
          }
        }
      }
      const loginBtn = document.querySelector('[data-e2e="top-login-button"], [data-e2e="nav-login-button"]');
      let likedTab = document.querySelector('[data-e2e="liked-tab"]');
      if (!likedTab) {
        const tabs = document.querySelectorAll('[role="tab"], p[class*="PLiked"], div[class*="DivTabItem"]');
        for (const t of tabs) {
          const tx = (t.innerText || '').trim().toLowerCase();
          if (tx === 'liked' || tx === 'أعجبتني' || tx === "j'aime" || tx === 'me gusta' || tx === 'curtidas') {
            likedTab = t;
            break;
          }
        }
      }
      const likedSelected = !!(likedTab && (
        likedTab.getAttribute('aria-selected') === 'true' ||
        String(likedTab.className || '').toLowerCase().includes('active')
      ));
      // Strictly select from Liked grid ONLY (never Activity popup!)
      const firstLikedEl = document.querySelector('[data-e2e="user-liked-item"] a[href*="/video/"]') || document.querySelector('[data-e2e="user-liked-item"] a') || document.querySelector('[data-e2e="user-liked-item"]');
      const likedCount = document.querySelectorAll('[data-e2e="user-liked-item"]').length;
      const modalNext = document.querySelector('[data-e2e="arrow-right"]');
      const modalPrev = document.querySelector('[data-e2e="arrow-left"]');
      const modalClose = document.querySelector('[data-e2e="browse-close"]');
      const browseContainer = document.querySelector('[class*="DivBrowserModeContainer"], [data-e2e="browse-video"]');
      const hasModal = !!(modalNext || modalPrev || modalClose || browseContainer);
      const vs = Array.from(document.querySelectorAll('video'));
      const activeV = vs.find(v => !v.paused) || vs[0] || null;
      const bodyLower = ((document.body && document.body.innerText) || '').slice(0, 2200).toLowerCase();
      const emptyLiked = likedSelected && likedCount === 0 && (
        bodyLower.includes('no liked videos') ||
        bodyLower.includes('liked videos are private') ||
        bodyLower.includes('لم تقم بالإعجاب') ||
        bodyLower.includes('الفيديوهات التي أعجبتك خاصة')
      );
      const hasCaptcha = !!(document.querySelector('#captcha-verify-image, .captcha_verify_container, [class*="captcha-verify"]'));
      const profileHref = navProf ? (navProf.getAttribute('href') || '') : (path.startsWith('/@') && !url.includes('/video/') ? path.split('?')[0] : '');
      const loggedIn = !!(navProf || (likedTab && !loginBtn) || (path.startsWith('/@') && document.querySelector('button[data-e2e="edit-profile-btn"]')));
      const loggedOut = !!(!loggedIn && (loginBtn || path.includes('/login')));
      return {
        url,
        path,
        rs,
        loggedIn,
        loggedOut,
        profileHref,
        likedTabFound: !!likedTab,
        likedSelected,
        likedCount,
        firstLikedHref: firstLikedEl ? (firstLikedEl.getAttribute('href') || '') : '',
        hasModal,
        hasVideo: vs.length > 0,
        videoPaused: activeV ? !!activeV.paused : true,
        videoMuted: activeV ? !!activeV.muted : false,
        emptyLiked,
        hasCaptcha
      };
    });
  }

  if (cmd === 'tiktok_click_profile') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      let a = document.querySelector('a[data-e2e="nav-profile"]');
      if (!a) {
        const links = document.querySelectorAll('a[href^="/@"]');
        for (const el of links) {
          const tx = (el.innerText || el.getAttribute('aria-label') || '').trim().toLowerCase();
          if (tx === 'profile' || tx === 'الملف الشخصي' || tx === 'profil') { a = el; break; }
        }
      }
      if (!a) return { clicked: false, error: 'nav-profile not found' };
      const href = a.getAttribute('href') || '';
      a.click();
      return { clicked: true, href };
    });
  }

  if (cmd === 'tiktok_click_liked') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      let t = document.querySelector('[data-e2e="liked-tab"]');
      if (!t) {
        const tabs = document.querySelectorAll('[role="tab"], p[class*="PLiked"], div[class*="DivTabItem"]');
        for (const el of tabs) {
          const tx = (el.innerText || '').trim().toLowerCase();
          if (tx === 'liked' || tx === 'أعجبتني' || tx === "j'aime" || tx === 'me gusta' || tx === 'curtidas') {
            t = el; break;
          }
        }
      }
      if (!t) return { clicked: false, error: 'liked-tab not found' };
      t.scrollIntoView({ block: 'center' });
      t.click();
      return { clicked: true, text: (t.innerText || '').trim() };
    });
  }

  if (cmd === 'tiktok_click_first_liked') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      // Strictly pick first item inside Liked grid — NEVER Activity/Inbox links!
      const el = document.querySelector('[data-e2e="user-liked-item"] a[href*="/video/"]') || document.querySelector('[data-e2e="user-liked-item"] a') || document.querySelector('[data-e2e="user-liked-item"]');
      if (!el) return { clicked: false, error: 'user-liked-item not found' };
      el.scrollIntoView({ block: 'center' });
      const href = el.getAttribute('href') || '';
      el.click();
      return { clicked: true, href };
    });
  }

  if (cmd === 'tiktok_probe_saved') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      const url = location.href || '';
      const path = location.pathname || '';
      const rs = document.readyState || 'loading';
      const isExcluded = (el) => {
        if (!el || !el.closest) return false;
        return !!el.closest('header, nav, [data-e2e="nav-bar"], [data-e2e="inbox-bar"], [class*="DivHeaderContainer"], [class*="DivSideNavContainer"], [class*="DivLeftSidebar"], [class*="Activity"], [role="dialog"]');
      };
      let navProf = document.querySelector('a[data-e2e="nav-profile"]');
      if (!navProf) {
        for (const a of document.querySelectorAll('a[href^="/@"]')) {
          const tx = (a.innerText || a.getAttribute('aria-label') || '').trim().toLowerCase();
          if (tx === 'profile' || tx === 'الملف الشخصي' || tx === 'profil') { navProf = a; break; }
        }
      }
      const loginBtn = document.querySelector('[data-e2e="top-login-button"], [data-e2e="nav-login-button"]');
      const favNames = ['favorites', 'favorite', 'favourite', 'favourites', 'saved', 'bookmarks', 'المفضلة', 'المحفوظات', 'محفوظات', 'favoris', 'enregistrés', 'favoritos', 'guardados', 'salvos'];
      let favTab = document.querySelector('[data-e2e="favorites-tab"], [data-e2e="favorite-tab"], [data-e2e="bookmark-tab"], [data-e2e="saved-tab"]');
      if (!favTab) {
        const tabs = document.querySelectorAll('[role="tab"], p[class*="PFavorite"], p[class*="PLiked"], div[class*="DivTabItem"], [class*="TabItem"]');
        for (const t of tabs) {
          const tx = (t.innerText || t.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim().toLowerCase();
          if (favNames.includes(tx) || favNames.some(n => tx.startsWith(n + ' '))) { favTab = t; break; }
        }
      }
      const favSelected = !!(favTab && (
        favTab.getAttribute('aria-selected') === 'true' ||
        String(favTab.className || '').toLowerCase().includes('active') ||
        String((favTab.parentElement && favTab.parentElement.className) || '').toLowerCase().includes('active')
      ));

      // Collections sub-tab inside Favorites
      const colRe = /^(collections?|المجموعات|مجموعات|colecciones|coleções|collecties|sammlungen)(\s+\d+[\d,.kKmM]*)?$/i;
      let colSubTab = document.querySelector('[data-e2e="sub-tab-collections"], #collections, [data-e2e="collections-tab"], [data-e2e="collection-tab"], [data-e2e="favorite-collections-tab"]');
      if (!colSubTab) {
        const subCands = document.querySelectorAll('button, [role="tab"], [role="button"]');
        for (const el of subCands) {
          if (isExcluded(el)) continue;
          const r = el.getBoundingClientRect();
          if (r.width < 12 || r.height < 12) continue;
          const tx = (el.innerText || '').replace(/\s+/g, ' ').trim();
          if (colRe.test(tx)) { colSubTab = el; break; }
        }
      }
      const colSubSelected = !!(colSubTab && (
        colSubTab.getAttribute('aria-selected') === 'true' ||
        colSubTab.getAttribute('aria-pressed') === 'true' ||
        colSubTab.getAttribute('data-state') === 'active' ||
        colSubTab.getAttribute('data-active') === 'true' ||
        String(colSubTab.className || '').toLowerCase().includes('active') ||
        String(colSubTab.className || '').toLowerCase().includes('selected') ||
        (getComputedStyle(colSubTab).borderBottomWidth && parseFloat(getComputedStyle(colSubTab).borderBottomWidth) >= 1.5 && getComputedStyle(colSubTab).borderBottomStyle !== 'none')
      ));

      // Extract collections from links & cards
      const collections = [];
      const seen = new Set();
      const pushCol = (rawName, rawHref, rawCount) => {
        let href = (rawHref || '').trim();
        if (href.startsWith('https://www.tiktok.com')) href = href.slice('https://www.tiktok.com'.length);
        if (href.startsWith('http://www.tiktok.com')) href = href.slice('http://www.tiktok.com'.length);
        if (href) href = href.split('?')[0].split('#')[0];
        let name = String(rawName || '').replace(/\s+/g, ' ').trim();
        let count = String(rawCount || '').replace(/\s+/g, ' ').trim();
        if (!count) {
          const m = name.match(/(\d[\d,.kKmM]*)\s*(?:videos?|فيديو|vidéos?|vídeos?|posts?|items?)?\s*$/i);
          if (m && name.length > m[0].length + 1) {
            count = m[1];
            name = name.slice(0, name.length - m[0].length).replace(/[·•|\-–]+$/g, '').trim();
          }
        }
        name = name.replace(/\s*(?:private|خاصة|privé|privado)\s*$/i, '').trim();
        if (!name && href && href.includes('/collection/')) {
          const seg = href.split('/collection/')[1] || '';
          try { name = decodeURIComponent(seg.replace(/-\d{10,}$/, '').replace(/[-_]+/g, ' ')).trim(); } catch { name = seg; }
        }
        if (!name || name.length > 80) return;
        const low = name.toLowerCase();
        if (['collections', 'collection', 'create', 'new collection', 'add', 'all', 'posts', 'videos', 'sounds', 'effects', 'products', 'favorites', 'liked', 'المجموعات', 'إنشاء', 'الكل', 'منشورات'].includes(low)) return;
        if (!href && collections.some(c => c.name.toLowerCase() === low)) return;
        const key = href ? ('h:' + href.toLowerCase()) : ('n:' + low);
        if (seen.has(key)) return;
        seen.add(key);
        let id = href ? href.replace(/[^a-zA-Z0-9_-]/g, '_') : low.replace(/[^a-z0-9\u0600-\u06ff]+/g, '_');
        collections.push({ id: id.slice(0, 80), name, href, count });
      };

      // Only extract collections when NOT already inside a specific /collection/... video grid!
      const hasModalPre = !!document.querySelector('[data-e2e="arrow-right"], [data-e2e="arrow-left"], [data-e2e="browse-close"], [class*="DivBrowserModeContainer"], [data-e2e="browse-video"]');
      if (!path.includes('/collection/') && !url.includes('/video/') && !hasModalPre) {
      // Method 1: Direct /collection/ links (most reliable & fastest!)
      for (const a of document.querySelectorAll('a[href*="/collection/"]')) {
        if (isExcluded(a)) continue;
        const href = a.getAttribute('href') || '';
        const textLines = (a.innerText || '').split('\n').map(s => s.trim()).filter(Boolean);
        let name = a.getAttribute('title') || a.getAttribute('aria-label') || textLines[0] || '';
        let count = textLines.length > 1 ? textLines[1] : '';
        if (textLines.length > 1 && /^\d+$/.test(textLines[0])) { count = textLines[0]; name = textLines[1]; }
        pushCol(name, href, count);
      }

      // Method 2: Collection cards without direct <a> href (only if Method 1 missed them!)
      const seenNames = new Set(collections.map(c => c.name.toLowerCase()));
      for (const card of document.querySelectorAll('[data-e2e*="collection-item"], [data-e2e*="collection-card"], [class*="DivCollectionCard"], [class*="CollectionItem"]')) {
        if (isExcluded(card)) continue;
        const a = card.querySelector('a[href*="/collection/"]') || (card.tagName === 'A' ? card : null);
        const href = a ? (a.getAttribute('href') || '') : '';
        const lines = (card.innerText || '').split('\n').map(s => s.trim()).filter(Boolean);
        let name = (card.querySelector('[data-e2e*="collection-title"], [class*="Title"], [class*="Name"], h3, h4, p') || {}).innerText || lines[0] || '';
        let count = (card.querySelector('[data-e2e*="collection-count"], [class*="Count"]') || {}).innerText || (lines.length > 1 ? lines[1] : '');
        if (!href && seenNames.has(String(name || '').replace(/\s+/g, ' ').trim().toLowerCase())) continue;
        pushCol(name, href, count);
        if (name) seenNames.add(String(name).replace(/\s+/g, ' ').trim().toLowerCase());
      }

      } // end !path.includes('/collection/')

      // Count visible video links in main content area (Favorites / Collection grid)
      const videoSet = new Set();
      const videoCands = document.querySelectorAll(
        '[data-e2e="collection-item"] a[href*="/video/"], ' +
        '[data-e2e="favorites-item"] a[href*="/video/"], ' +
        '[data-e2e="user-favorite-item"] a[href*="/video/"], ' +
        '[data-e2e="user-post-item"] a[href*="/video/"], ' +
        'main a[href*="/video/"], ' +
        '[class*="DivVideoFeedV2"] a[href*="/video/"]'
      );
      for (const v of videoCands) {
        if (isExcluded(v)) continue;
        const r = v.getBoundingClientRect();
        if (r.width < 36 || r.height < 36) continue;
        const h = (v.getAttribute('href') || '').split('?')[0];
        if (h.includes('/video/')) videoSet.add(h);
      }

      const modalNext = document.querySelector('[data-e2e="arrow-right"]');
      const modalPrev = document.querySelector('[data-e2e="arrow-left"]');
      const modalClose = document.querySelector('[data-e2e="browse-close"]');
      const browseContainer = document.querySelector('[class*="DivBrowserModeContainer"], [data-e2e="browse-video"]');
      const hasModal = !!(modalNext || modalPrev || modalClose || browseContainer);
      const vs = Array.from(document.querySelectorAll('video'));
      const activeV = vs.find(v => !v.paused) || vs[0] || null;
      const bodyLower = ((document.body && document.body.innerText) || '').slice(0, 2400).toLowerCase();
      const emptySaved = (favSelected || path.includes('/collection/')) && videoSet.size === 0 && collections.length === 0 && (
        bodyLower.includes('no favorite videos') ||
        bodyLower.includes('favorite videos are private') ||
        bodyLower.includes('favorites are private') ||
        bodyLower.includes('no videos in this collection') ||
        bodyLower.includes('this collection is empty') ||
        bodyLower.includes('لا توجد فيديوهات') ||
        bodyLower.includes('المفضلة خاصة')
      );
      const hasCaptcha = !!(document.querySelector('#captcha-verify-image, .captcha_verify_container, [class*="captcha-verify"]'));
      const profileHref = navProf ? (navProf.getAttribute('href') || '') : (path.startsWith('/@') && !url.includes('/video/') && !url.includes('/collection/') ? path.split('?')[0] : '');
      const loggedIn = !!(navProf || (favTab && !loginBtn) || (path.startsWith('/@') && document.querySelector('button[data-e2e="edit-profile-btn"]')));
      const loggedOut = !!(!loggedIn && (loginBtn || path.includes('/login')));
      return {
        url,
        path,
        rs,
        loggedIn,
        loggedOut,
        profileHref,
        favTabFound: !!favTab,
        favSelected,
        colSubTabFound: !!colSubTab,
        colSubSelected,
        onCollectionPage: path.includes('/collection/'),
        collectionsCount: collections.length,
        collections,
        savedVideoCount: videoSet.size,
        hasModal,
        hasVideo: vs.length > 0,
        videoPaused: activeV ? !!activeV.paused : true,
        videoMuted: activeV ? !!activeV.muted : false,
        emptySaved,
        hasCaptcha
      };
    });
  }

  if (cmd === 'tiktok_click_favorites') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      const favNames = ['favorites', 'favorite', 'favourite', 'favourites', 'saved', 'bookmarks', 'المفضلة', 'المحفوظات', 'محفوظات', 'favoris', 'enregistrés', 'favoritos', 'guardados', 'salvos'];
      let t = document.querySelector('[data-e2e="favorites-tab"], [data-e2e="favorite-tab"], [data-e2e="bookmark-tab"], [data-e2e="saved-tab"]');
      if (!t) {
        for (const el of document.querySelectorAll('[role="tab"], p[class*="PFavorite"], div[class*="DivTabItem"], [class*="TabItem"]')) {
          const tx = (el.innerText || el.getAttribute('aria-label') || '').replace(/\s+/g, ' ').trim().toLowerCase();
          if (favNames.includes(tx) || favNames.some(n => tx.startsWith(n + ' '))) { t = el; break; }
        }
      }
      if (!t) return { clicked: false, error: 'favorites-tab not found' };
      t.scrollIntoView({ block: 'center' });
      t.click();
      return { clicked: true, text: (t.innerText || '').trim() };
    });
  }

  if (cmd === 'tiktok_click_collections_subtab') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      const isExcluded = (el) => el && el.closest && !!el.closest('header, nav, [data-e2e="nav-bar"], [data-e2e="inbox-bar"], [class*="DivHeaderContainer"], [class*="DivSideNavContainer"], [class*="DivLeftSidebar"], [role="dialog"]');
      const colRe = /^(collections?|المجموعات|مجموعات|colecciones|coleções|collecties|sammlungen)(\s+\d+[\d,.kKmM]*)?$/i;
      let t = document.querySelector('[data-e2e="sub-tab-collections"], #collections, [data-e2e="collections-tab"], [data-e2e="collection-tab"], [data-e2e="favorite-collections-tab"]');
      if (!t) {
        for (const el of document.querySelectorAll('button, [role="tab"], [role="button"]')) {
          if (isExcluded(el)) continue;
          const r = el.getBoundingClientRect();
          if (r.width < 12 || r.height < 12) continue;
          const tx = (el.innerText || '').replace(/\s+/g, ' ').trim();
          if (colRe.test(tx)) { t = el; break; }
        }
      }
      if (!t) return { clicked: false, error: 'collections subtab not found' };
      t.scrollIntoView({ block: 'center' });
      const r = t.getBoundingClientRect();
      // Convert viewport CSS px -> real OS screen px (handles Chrome zoom & popup titlebar!)
      const scale = (window.innerWidth > 0 && window.outerWidth > 0) ? (window.outerWidth / window.innerWidth) : 1;
      const chromeLeft = 0;
      const chromeTop = Math.max(0, Math.round(window.outerHeight - (window.innerHeight * scale)));
      const cx = r.left + (r.width / 2);
      const cy = r.top + (r.height / 2);
      const absX = Math.round(window.screenX + chromeLeft + (cx * scale));
      const absY = Math.round(window.screenY + chromeTop + (cy * scale));
      try { t.click(); } catch {}
      return {
        clicked: true,
        text: (t.innerText || '').replace(/\s+/g, ' ').trim(),
        screenX: absX,
        screenY: absY,
        scale: Number(scale.toFixed(3)),
        rect: [Math.round(r.x), Math.round(r.y), Math.round(r.width), Math.round(r.height)]
      };
    });
  }

  if (cmd === 'tiktok_scroll_bottom') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      window.scrollTo({ top: document.documentElement.scrollHeight, behavior: 'auto' });
      return { scrollY: Math.round(window.scrollY), scrollH: Math.round(document.documentElement.scrollHeight) };
    });
  }

  if (cmd === 'tiktok_click_collection') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const colName = String(msg.name || '').trim();
    const colHref = String(msg.href || '').trim();
    return await execInTab(tab.id, (targetName, targetHref) => {
      const isExcluded = (el) => el && el.closest && !!el.closest('header, nav, [data-e2e="nav-bar"], [data-e2e="inbox-bar"], [class*="DivHeaderContainer"], [class*="DivSideNavContainer"], [class*="DivLeftSidebar"], [role="dialog"]');
      const norm = (s) => String(s || '').replace(/\s+/g, ' ').trim().toLowerCase();
      const tName = norm(targetName);
      const tHref = targetHref.replace(/^https?:\/\/www\.tiktok\.com/i, '').split('?')[0].toLowerCase();
      let chosen = null;

      if (tHref) {
        for (const a of document.querySelectorAll('a[href*="/collection/"]')) {
          if (isExcluded(a)) continue;
          const h = (a.getAttribute('href') || '').replace(/^https?:\/\/www\.tiktok\.com/i, '').split('?')[0].toLowerCase();
          if (h === tHref || (tHref.length > 8 && h.includes(tHref))) { chosen = a; break; }
        }
      }
      if (!chosen && tName) {
        const cards = Array.from(document.querySelectorAll('a[href*="/collection/"], [data-e2e*="collection-item"], [data-e2e*="collection-card"], [class*="DivCollectionCard"], [class*="CollectionItem"]'));
        chosen = cards.find(el => {
          if (isExcluded(el)) return false;
          const lines = (el.innerText || '').split('\n').map(norm).filter(Boolean);
          return lines[0] === tName || norm(el.getAttribute('title')) === tName || norm(el.getAttribute('aria-label')) === tName;
        }) || cards.find(el => {
          if (isExcluded(el)) return false;
          return norm(el.innerText).includes(tName);
        }) || null;
      }
      if (!chosen) return { clicked: false, error: 'collection not found: ' + (targetName || targetHref) };
      const innerA = chosen.tagName === 'A' ? chosen : (chosen.querySelector('a[href*="/collection/"]') || chosen);
      innerA.scrollIntoView({ block: 'center' });
      const foundHref = innerA.getAttribute('href') || '';
      innerA.click();
      return { clicked: true, href: foundHref, text: (chosen.innerText || '').replace(/\s+/g, ' ').trim().slice(0, 80) };
    }, [colName, colHref]);
  }

  if (cmd === 'tiktok_click_first_saved') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    return await execInTab(tab.id, () => {
      const isExcluded = (el) => el && el.closest && !!el.closest('header, nav, [data-e2e="nav-bar"], [data-e2e="inbox-bar"], [class*="DivHeaderContainer"], [class*="DivSideNavContainer"], [class*="DivLeftSidebar"], [class*="Activity"], [role="dialog"]');
      const selectors = [
        '[data-e2e="collection-item"] a[href*="/video/"]',
        '[data-e2e="favorites-item"] a[href*="/video/"]',
        '[data-e2e="user-favorite-item"] a[href*="/video/"]',
        '[data-e2e="user-post-item"] a[href*="/video/"]',
        'main a[href*="/video/"]',
        '[class*="DivVideoFeedV2"] a[href*="/video/"]'
      ];
      for (const sel of selectors) {
        for (const el of document.querySelectorAll(sel)) {
          if (isExcluded(el)) continue;
          const r = el.getBoundingClientRect();
          if (r.width < 36 || r.height < 36) continue;
          el.scrollIntoView({ block: 'center' });
          const href = el.getAttribute('href') || '';
          el.click();
          return { clicked: true, href, selector: sel };
        }
      }
      return { clicked: false, error: 'no saved/collection video link found' };
    });
  }

  if (cmd === 'tiktok_modal_nav') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const dir = String(msg.dir || 'next');
    return await execInTab(tab.id, (action) => {
      if (action === 'next' || action === 'prev') {
        const sel = action === 'next' ? '[data-e2e="arrow-right"]' : '[data-e2e="arrow-left"]';
        const btn = document.querySelector(sel);
        if (btn && !btn.disabled && btn.getAttribute('aria-disabled') !== 'true') {
          btn.click();
          return { ok: true, method: 'button', dir: action, url: location.href };
        }
        // Fallback: keyboard ArrowDown / ArrowUp
        const key = action === 'next' ? 'ArrowDown' : 'ArrowUp';
        const kc = action === 'next' ? 40 : 38;
        const tgt = document.activeElement || document.body;
        for (const tp of ['keydown', 'keyup']) {
          tgt.dispatchEvent(new KeyboardEvent(tp, { key, code: key, keyCode: kc, which: kc, bubbles: true, cancelable: true }));
        }
        return { ok: true, method: 'key', dir: action, url: location.href };
      }
      if (action === 'close_modal') {
        const c = document.querySelector('[data-e2e="browse-close"]');
        if (c) { c.click(); return { ok: true, closed: true }; }
        return { ok: false, closed: false };
      }
      const vs = Array.from(document.querySelectorAll('video'));
      // Prefer video inside browse modal or largest visible video
      let target = null;
      const modalV = document.querySelector('[class*="DivBrowserModeContainer"] video');
      if (modalV) target = modalV;
      if (!target) {
        target = vs.find(v => !v.paused) || vs.sort((a, b) => {
          const ra = a.getBoundingClientRect();
          const rb = b.getBoundingClientRect();
          return (rb.width * rb.height) - (ra.width * ra.height);
        })[0] || null;
      }
      if (!target) return { ok: false, error: 'no video' };
      if (action === 'play_pause') {
        if (target.paused) {
          target.play().catch(() => {});
          return { ok: true, paused: false, muted: target.muted };
        } else {
          target.pause();
          return { ok: true, paused: true, muted: target.muted };
        }
      }
      if (action === 'unmute_play') {
        try {
          target.muted = false;
          target.volume = 1.0;
          if (target.paused) target.play().catch(() => {});
        } catch {}
        return { ok: true, paused: target.paused, muted: target.muted };
      }
      if (action === 'mute') {
        target.muted = true;
        return { ok: true, muted: true };
      }
      if (action === 'unmute') {
        target.muted = false;
        return { ok: true, muted: false };
      }
      if (action === 'toggle_mute') {
        target.muted = !target.muted;
        return { ok: true, muted: target.muted };
      }
      return { ok: false, error: 'unknown action' };
    }, [dir]);
  }

  if (cmd === 'tiktok_mini_css') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const enable = msg.enabled !== false;
    return await execInTab(tab.id, (on, cssText) => {
      const id = 'pc-ctrl-tiktok-mini';
      let el = document.getElementById(id);
      if (!on) {
        if (el) el.remove();
        return { mini: false };
      }
      if (!el) {
        el = document.createElement('style');
        el.id = id;
        (document.head || document.documentElement).appendChild(el);
      }
      el.textContent = cssText;
      return { mini: true };
    }, [enable, TIKTOK_MINI_CSS]);
  }

  if (cmd === 'dom') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const max = Number(msg.max || 80);
    return await execInTab(tab.id, (maxItems) => {
      const els = Array.from(document.querySelectorAll('a,button,input,textarea,select,[role="button"],[role="link"],[role="menuitem"],[role="tab"],video'));
      const out = [];
      for (const el of els) {
        if (out.length >= maxItems) break;
        const r = el.getBoundingClientRect();
        if (r.width < 4 || r.height < 4 || r.bottom < 0 || r.right < 0 || r.top > innerHeight + 500) continue;
        const st = getComputedStyle(el);
        if (st.visibility === 'hidden' || st.display === 'none' || Number(st.opacity) === 0) continue;
        const txt = (el.innerText || el.getAttribute('aria-label') || el.getAttribute('title') || el.getAttribute('placeholder') || el.value || '').replace(/\s+/g, ' ').trim().slice(0, 75);
        const href = el.getAttribute('href') || '';
        if (!txt && !href && el.tagName !== 'INPUT' && el.tagName !== 'VIDEO') continue;
        out.push({
          i: out.length,
          tag: el.tagName.toLowerCase(),
          role: el.getAttribute('role') || undefined,
          text: txt || undefined,
          href: href ? href.slice(0, 95) : undefined,
          rect: [Math.round(r.x), Math.round(r.y), Math.round(r.width), Math.round(r.height)]
        });
      }
      return { title: document.title, url: location.href, count: out.length, items: out };
    }, [max]);
  }

  if (cmd === 'text') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const max = Number(msg.max || 2500);
    return await execInTab(tab.id, (maxLen) => ({
      title: document.title,
      url: location.href,
      text: ((document.body && document.body.innerText) || '').slice(0, maxLen)
    }), [max]);
  }

  if (cmd === 'click') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const target = String(msg.target || '').trim();
    if (!target) throw new Error('Missing click target');
    return await execInTab(tab.id, (q) => {
      let el = null;
      try { el = document.querySelector(q); } catch {}
      if (!el) {
        const ql = q.toLowerCase();
        const cands = Array.from(document.querySelectorAll('a,button,[role="button"],[role="link"],[role="menuitem"],[role="tab"],input[type="submit"],span,div'));
        el = cands.find(e => {
          const r = e.getBoundingClientRect();
          if (r.width < 4 || r.height < 4) return false;
          const aria = (e.getAttribute('aria-label') || '').trim().toLowerCase();
          const title = (e.getAttribute('title') || '').trim().toLowerCase();
          const txt = (e.innerText || '').trim().toLowerCase();
          return aria === ql || title === ql || txt === ql;
        }) || cands.find(e => {
          const r = e.getBoundingClientRect();
          if (r.width < 4 || r.height < 4) return false;
          const aria = (e.getAttribute('aria-label') || '').toLowerCase();
          const title = (e.getAttribute('title') || '').toLowerCase();
          const txt = (e.innerText || '').trim().toLowerCase();
          return (aria && aria.includes(ql)) || (title && title.includes(ql)) || (txt && txt.length < 90 && txt.includes(ql));
        });
      }
      if (!el) return { clicked: false, error: 'Element not found: ' + q };
      el.scrollIntoView({ block: 'center', inline: 'center' });
      el.click();
      return {
        clicked: true,
        tag: el.tagName.toLowerCase(),
        text: (el.innerText || el.getAttribute('aria-label') || el.getAttribute('title') || '').replace(/\s+/g, ' ').trim().slice(0, 70),
        href: el.getAttribute('href') || undefined
      };
    }, [target]);
  }

  if (cmd === 'type') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const selector = String(msg.selector || 'input,textarea');
    const text = String(msg.text || '');
    const enter = !!msg.enter;
    return await execInTab(tab.id, (sel, val, pressEnter) => {
      const el = document.querySelector(sel);
      if (!el) return { typed: false, error: 'Input not found: ' + sel };
      el.focus();
      const proto = el.tagName === 'TEXTAREA' ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
      const setter = Object.getOwnPropertyDescriptor(proto, 'value')?.set;
      if (setter) setter.call(el, val);
      else el.value = val;
      el.dispatchEvent(new Event('input', { bubbles: true }));
      el.dispatchEvent(new Event('change', { bubbles: true }));
      if (pressEnter) {
        el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
        el.dispatchEvent(new KeyboardEvent('keypress', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
        el.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter', code: 'Enter', keyCode: 13, which: 13, bubbles: true }));
        if (el.form && typeof el.form.requestSubmit === 'function') {
          try { el.form.requestSubmit(); } catch { el.form.submit(); }
        }
      }
      return { typed: true, value: el.value };
    }, [selector, text, enter]);
  }

  if (cmd === 'scroll') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const dy = Number(msg.dy ?? 600);
    return await execInTab(tab.id, (delta) => {
      window.scrollBy({ top: delta, behavior: 'smooth' });
      return { scrollY: Math.round(window.scrollY), maxScroll: Math.round(document.documentElement.scrollHeight - window.innerHeight) };
    }, [dy]);
  }

  if (cmd === 'video') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    const action = String(msg.action || 'status');
    return await execInTab(tab.id, (act) => {
      const vs = Array.from(document.querySelectorAll('video'));
      if (!vs.length) return { found: false, error: 'No <video> elements found' };
      const v = vs.find(x => !x.paused) || vs[0];
      if (act === 'play') v.play().catch(() => {});
      else if (act === 'pause') v.pause();
      else if (act === 'mute') v.muted = true;
      else if (act === 'unmute') v.muted = false;
      return {
        found: true,
        count: vs.length,
        videos: vs.slice(0, 4).map(x => ({
          paused: x.paused,
          muted: x.muted,
          currentTime: Number((x.currentTime || 0).toFixed(2)),
          duration: Number((x.duration || 0).toFixed(2))
        }))
      };
    }, [action]);
  }

  if (cmd === 'shot') {
    const tab = await resolveTab(msg.tabQuery, msg.tabId);
    await chrome.tabs.update(tab.id, { active: true });
    await new Promise(r => setTimeout(r, 120));
    const q = Math.min(100, Math.max(20, Number(msg.quality || 76)));
    const dataUrl = await chrome.tabs.captureVisibleTab(tab.windowId, { format: 'jpeg', quality: q });
    const b64 = dataUrl.split(',')[1] || '';
    return { tabId: tab.id, title: tab.title, url: tab.url, jpeg_b64: b64 };
  }

  if (cmd === 'reload_ext') {
    setTimeout(() => { try { chrome.runtime.reload(); } catch {} }, 120);
    return { reloading: true };
  }

  throw new Error('Unknown extension command: ' + cmd);
}

connect();

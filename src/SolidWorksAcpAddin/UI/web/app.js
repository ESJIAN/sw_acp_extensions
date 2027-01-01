(function() {
  'use strict';

  const host = window.chrome && window.chrome.webview
    ? (msg) => window.chrome.webview.postMessage(msg)
    : (msg) => console.log('Host post:', msg);

  const { icon, iconSpan, hydrateIcons } = window.AcpIcons;
  const {
    escapeHtml,
    renderRichContent,
    setKnownEntitiesProvider,
    copyTextSafe,
    isLocalFileUrl,
    normalizeLocalPath,
    getFilenameFromPath,
    buildImageCardHtml, buildImageGridHtml
  } = window.AcpMarkdown;

  const GROUP_COLORS = ['#22c55e', '#3b82f6', '#f59e0b', '#a855f7', '#06b6d4', '#ec4899'];
  const THOUGHT_CN = { low: '低', medium: '中', high: '高', xhigh: '超高', extra: '超高' };
  const SCROLL_BOTTOM_THRESHOLD = 48;
  const IMAGE_CACHE_MAX = 60;
  const BUSY_SEND_MODE_KEY = 'swAcp.busySendMode';
  const BUSY_MODE_TOOLTIPS = {
    queue: '运行中发送模式：队列模式（当前回合结束后自动依次发送；点击切换为打断模式，Alt+Enter 临时反选）',
    interrupt: '运行中发送模式：打断模式（立即中断当前回合并发送新消息；点击切换为队列模式，Alt+Enter 临时反选）'
  };

  const imageCache = new Map();        // normalizedPathLower -> { dataUrl, sizeBytes, resolvedPath }
  const imageErrorCache = new Map();   // normalizedPathLower -> error string
  const pendingImagePaths = new Set(); // normalizedPathLower currently requested
  const pendingImageReqMap = new Map();// requestId -> { key, rawPath }
  let imageReqSeq = 0;

  const lightboxState = {
    items: [],     // [{ src, kind, name, resolvedSrc }]
    index: 0,
    zoomScale: 1,
    isOpen: false
  };

  const state = {
    settings: null,
    connected: false,
    connecting: false,
    busy: false,
    busySendMode: 'queue',
    promptQueues: {},
    queuePausedByConv: {},
    pendingInterrupt: null,
    awaitingCancelForInterrupt: false,
    queueSeq: 0,
    lastConnInfo: null,
    sessionModes: null,
    sessionModels: null,
    configOptions: null,
    selection: { documentTitle: '', documentPath: '', documentType: 'None', activeConfiguration: '', selections: [] },
    inspectedIndex: -1,
    memoryState: { groups: [], conversations: [] },
    activeConv: { id: '', title: 'New Chat', groupId: '', entries: [] },
    obsPartScope: '__current__',
    modalPickedColor: '#22c55e',
    ctxHoverText: '上下文占用率 0% (0 / 200k)',
    pendingConfirmKey: '',
    saveTimer: null,
    modalCallback: null,
    activeAssistantEl: null,
    activeAssistantText: '',
    activeAssistantEntry: null,
    assistantRenderRaf: null,
    activeThoughtEl: null,
    activeThoughtText: '',
    activeProcessGroup: null,
    toolCards: {},
    planCardEl: null,
    activePlanEntry: null,
    turns: [],
    activeTurnIndex: -1,
    autoScrollEnabled: true
  };

  const el = (id) => document.getElementById(id);

  hydrateIcons(document);

  // Wire active selection / document entity names into markdown.js so inline `code` only highlights real CAD entities
  let entitySelection, entityNames;
  setKnownEntitiesProvider(() => {
    if (entityNames && entitySelection === state.selection) return entityNames;
    const names = new Set();
    const sel = state.selection || {};
    if (sel.documentTitle) {
      names.add(String(sel.documentTitle).trim());
      names.add(String(sel.documentTitle).trim().toLowerCase());
    }
    if (Array.isArray(sel.selections)) {
      sel.selections.forEach((item) => {
        if (!item) return;
        [item.name, item.ownerFeatureName, item.componentName, item.featureTypeName].forEach((val) => {
          if (val) {
            const v = String(val).trim();
            names.add(v);
            names.add(v.toLowerCase());
          }
        });
        if (Array.isArray(item.parentFeatures)) item.parentFeatures.forEach((p) => p && names.add(String(p).trim()));
        if (Array.isArray(item.childFeatures)) item.childFeatures.forEach((c) => c && names.add(String(c).trim()));
        if (Array.isArray(item.dimensions)) {
          item.dimensions.forEach((d) => d && d.name && names.add(String(d.name).trim()));
        }
      });
    }
    entitySelection = state.selection;
    entityNames = names;
    return names;
  });

  // Global click delegation
  document.addEventListener('click', (ev) => {
    const copyBtn = ev.target && ev.target.closest ? ev.target.closest('.code-copy') : null;
    if (copyBtn) {
      const raw = decodeURIComponent(copyBtn.getAttribute('data-copy') || '');
      copyTextSafe(raw);
      const oldText = copyBtn.textContent;
      copyBtn.textContent = '已复制';
      setTimeout(() => { copyBtn.textContent = oldText; }, 1200);
      return;
    }

    if (!ev.target || !ev.target.closest || !ev.target.closest('#tabContextMenu')) {
      closeTabContextMenu();
    }

    if (!ev.target || !ev.target.closest || !ev.target.closest('#bottomDock')) {
      closeAllComposerPopovers();
    }

    const entityChip = ev.target && ev.target.closest ? ev.target.closest('.sw-entity-ref') : null;
    if (entityChip) {
      ev.preventDefault();
      try {
        const selText = window.getSelection && window.getSelection().toString();
        if (selText && selText.length > 0) return;
      } catch (_) {}
      const targetName = (entityChip.getAttribute('data-sw-target') || entityChip.textContent || '').trim();
      if (!targetName) return;
      entityChip.classList.add('locating');
      setTimeout(() => entityChip.classList.remove('locating'), 650);
      host({ type: 'locate_entity_by_name', name: targetName, zoom: true });
      return;
    }

    const imgTrigger = ev.target && ev.target.closest ? ev.target.closest('.chat-img-card, .chat-img-chip') : null;
    if (imgTrigger) {
      ev.preventDefault();
      openLightboxFromElement(imgTrigger);
      return;
    }

    const localFileBtn = ev.target && ev.target.closest ? ev.target.closest('.local-file-link') : null;
    if (localFileBtn) {
      ev.preventDefault();
      const localPath = localFileBtn.getAttribute('data-local-path') || '';
      if (localPath) {
        host({ type: 'open_local_file', path: localPath, revealInExplorer: false });
      }
      return;
    }
  });

  document.addEventListener('keydown', (ev) => {
    if (ev.key === 'Enter' || ev.key === ' ') {
      const active = document.activeElement;
      if (active && active.classList && active.classList.contains('chat-img-card')) {
        ev.preventDefault();
        openLightboxFromElement(active);
      }
    }
  });

  // ==================== Image Cache, Hydration & Lightbox ====================
  function cacheKeyForPath(rawPath) {
    const norm = normalizeLocalPath(rawPath) || String(rawPath || '').trim();
    return norm.toLowerCase();
  }

  function putImageCache(key, entry) {
    if (imageCache.has(key)) imageCache.delete(key);
    imageCache.set(key, entry);
    imageErrorCache.delete(key);
    while (imageCache.size > IMAGE_CACHE_MAX) {
      const oldestKey = imageCache.keys().next().value;
      imageCache.delete(oldestKey);
    }
  }

  function applyImageResultToCard(cardEl, dataUrl, errorMsg) {
    if (!cardEl) return;
    const imgEl = cardEl.querySelector('img');
    const skelEl = cardEl.querySelector('.chat-img-skeleton');
    if (dataUrl && imgEl) {
      imgEl.src = dataUrl;
      cardEl.classList.remove('is-loading', 'is-error');
      if (skelEl) skelEl.style.display = 'none';
    } else {
      cardEl.classList.remove('is-loading');
      cardEl.classList.add('is-error');
      if (skelEl) {
        skelEl.style.display = '';
        const span = skelEl.querySelector('span');
        if (span) span.textContent = errorMsg || '图片不可用 / 文件不存在';
      }
    }
  }

  function requestLocalImage(rawPath) {
    const key = cacheKeyForPath(rawPath);
    if (!key || imageCache.has(key) || imageErrorCache.has(key) || pendingImagePaths.has(key)) {
      return;
    }
    pendingImagePaths.add(key);
    const requestId = `img_${++imageReqSeq}`;
    pendingImageReqMap.set(requestId, { key, rawPath });
    host({ type: 'load_local_image', requestId, path: rawPath });
  }

  function hydrateChatImages(scopeEl) {
    const root = scopeEl || el('chatStream');
    if (!root || !root.querySelectorAll) return;

    const cards = root.querySelectorAll('.chat-img-card[data-img-src]');
    cards.forEach((card) => {
      const rawSrc = card.getAttribute('data-img-src') || '';
      const kind = card.getAttribute('data-img-kind') || 'direct';
      if (kind === 'local') {
        const key = cacheKeyForPath(rawSrc);
        if (imageCache.has(key)) {
          applyImageResultToCard(card, imageCache.get(key).dataUrl, null);
        } else if (imageErrorCache.has(key)) {
          applyImageResultToCard(card, null, imageErrorCache.get(key));
        } else {
          card.classList.add('is-loading');
          card.classList.remove('is-error');
          requestLocalImage(rawSrc);
        }
      } else {
        const imgEl = card.querySelector('img');
        if (imgEl && !imgEl._acpBoundError) {
          imgEl._acpBoundError = true;
          imgEl.addEventListener('error', () => {
            applyImageResultToCard(card, null, '图片加载失败');
          });
        }
      }
    });

    // Also prefetch local images referenced only by chips (e.g. inside blockquotes/tables)
    const chips = root.querySelectorAll('.chat-img-chip[data-img-src][data-img-kind="local"]');
    chips.forEach((chip) => {
      const rawSrc = chip.getAttribute('data-img-src') || '';
      requestLocalImage(rawSrc);
    });
  }

  function handleLocalImageLoaded(msg) {
    const reqId = msg.requestId || '';
    const info = pendingImageReqMap.get(reqId);
    pendingImageReqMap.delete(reqId);

    const rawPath = msg.resolvedPath || msg.path || (info ? info.rawPath : '');
    const key = info ? info.key : cacheKeyForPath(rawPath);
    pendingImagePaths.delete(key);

    if (msg.ok && msg.dataUrl) {
      putImageCache(key, {
        dataUrl: msg.dataUrl,
        sizeBytes: msg.sizeBytes || 0,
        resolvedPath: msg.resolvedPath || rawPath
      });
    } else {
      imageErrorCache.set(key, msg.error || '图片不可用 / 文件不存在');
    }

    // Update all matching cards currently in the DOM
    const allCards = document.querySelectorAll('.chat-img-card[data-img-kind="local"][data-img-src]');
    allCards.forEach((card) => {
      const cardKey = cacheKeyForPath(card.getAttribute('data-img-src') || '');
      if (cardKey === key) {
        if (msg.ok && msg.dataUrl) {
          applyImageResultToCard(card, msg.dataUrl, null);
        } else {
          applyImageResultToCard(card, null, msg.error || '图片不可用 / 文件不存在');
        }
      }
    });

    // If lightbox is currently showing this image, refresh it immediately
    if (lightboxState.isOpen && lightboxState.items.length > 0) {
      const curItem = lightboxState.items[lightboxState.index];
      if (curItem && curItem.kind === 'local' && cacheKeyForPath(curItem.src) === key) {
        renderLightboxCurrentItem();
      }
    }
  }

  function collectLightboxItemsFromTrigger(triggerEl) {
    const scope = triggerEl.closest('.msg, .tool-card') || el('chatStream');
    const seen = new Set();
    const items = [];

    // Prefer cards first so captions/order match visual grid, then fall back to chips
    const nodes = scope.querySelectorAll('.chat-img-card[data-img-src], .chat-img-chip[data-img-src]');
    nodes.forEach((node) => {
      const src = node.getAttribute('data-img-src') || '';
      const kind = node.getAttribute('data-img-kind') || 'direct';
      const name = node.getAttribute('data-img-name') || getFilenameFromPath(src);
      const dedupKey = `${kind}:${kind === 'local' ? cacheKeyForPath(src) : src}`;
      if (!src || seen.has(dedupKey)) return;
      seen.add(dedupKey);
      items.push({ src, kind, name });
    });

    if (items.length === 0) {
      const src = triggerEl.getAttribute('data-img-src') || '';
      const kind = triggerEl.getAttribute('data-img-kind') || 'direct';
      const name = triggerEl.getAttribute('data-img-name') || getFilenameFromPath(src);
      if (src) items.push({ src, kind, name });
    }
    return items;
  }

  function openLightboxFromElement(triggerEl) {
    const clickedSrc = triggerEl.getAttribute('data-img-src') || '';
    const clickedKind = triggerEl.getAttribute('data-img-kind') || 'direct';
    const items = collectLightboxItemsFromTrigger(triggerEl);
    if (items.length === 0) return;

    const clickedKey = `${clickedKind}:${clickedKind === 'local' ? cacheKeyForPath(clickedSrc) : clickedSrc}`;
    const startIdx = Math.max(0, items.findIndex((it) => {
      const k = `${it.kind}:${it.kind === 'local' ? cacheKeyForPath(it.src) : it.src}`;
      return k === clickedKey;
    }));

    showLightbox(items, startIdx);
  }

  function showLightbox(items, startIdx) {
    lightboxState.items = items;
    lightboxState.index = startIdx;
    lightboxState.zoomScale = 1;
    lightboxState.isOpen = true;

    const modal = el('imgLightbox');
    if (modal) {
      modal.classList.add('open');
      modal.setAttribute('aria-hidden', 'false');
    }
    renderLightboxCurrentItem();
  }

  function closeLightbox() {
    lightboxState.isOpen = false;
    lightboxState.zoomScale = 1;
    const modal = el('imgLightbox');
    if (modal) {
      modal.classList.remove('open');
      modal.setAttribute('aria-hidden', 'true');
    }
    const imgEl = el('lightboxImg');
    if (imgEl) {
      imgEl.style.transform = '';
      imgEl.classList.remove('is-zoomed');
    }
  }

  function applyLightboxZoom(scale) {
    const next = Math.max(1, Math.min(3, Number(scale) || 1));
    lightboxState.zoomScale = next;
    const imgEl = el('lightboxImg');
    const zoomBtn = el('btnLightboxZoom');
    if (imgEl) {
      if (next <= 1.01) {
        imgEl.style.transform = '';
        imgEl.classList.remove('is-zoomed');
      } else {
        imgEl.style.transform = `scale(${next.toFixed(2)})`;
        imgEl.classList.add('is-zoomed');
      }
    }
    if (zoomBtn) {
      zoomBtn.innerHTML = icon(next > 1.01 ? 'zoomOut' : 'zoomIn', 14);
      zoomBtn.title = next > 1.01 ? `缩小至适应窗口 (${Math.round(next * 100)}%)` : '放大查看';
    }
  }

  function renderLightboxCurrentItem() {
    const items = lightboxState.items;
    if (!items || items.length === 0) return;
    const item = items[lightboxState.index] || items[0];

    el('lightboxCaption').textContent = item.name || getFilenameFromPath(item.src);
    el('lightboxCaption').title = item.src.startsWith('data:') ? item.name : item.src;
    const counter = el('lightboxCounter');
    counter.textContent = `${lightboxState.index + 1} / ${items.length}`;
    counter.style.display = items.length > 1 ? 'inline-block' : 'none';

    const prevBtn = el('btnLightboxPrev');
    const nextBtn = el('btnLightboxNext');
    prevBtn.hidden = items.length <= 1;
    nextBtn.hidden = items.length <= 1;

    const isLocal = item.kind === 'local';
    el('btnLightboxOpenExt').style.display = isLocal ? 'inline-flex' : 'none';
    el('btnLightboxReveal').style.display = isLocal ? 'inline-flex' : 'none';

    const imgEl = el('lightboxImg');
    const errEl = el('lightboxError');
    errEl.style.display = 'none';
    applyLightboxZoom(1);

    if (isLocal) {
      const key = cacheKeyForPath(item.src);
      if (imageCache.has(key)) {
        imgEl.style.display = 'block';
        imgEl.src = imageCache.get(key).dataUrl;
        imgEl.alt = item.name || '';
      } else if (imageErrorCache.has(key)) {
        imgEl.style.display = 'none';
        errEl.textContent = `无法预览图片：${imageErrorCache.get(key)}`;
        errEl.style.display = 'block';
      } else {
        imgEl.style.display = 'none';
        errEl.textContent = '正在加载本地图片...';
        errEl.style.display = 'block';
        requestLocalImage(item.src);
      }
    } else {
      imgEl.style.display = 'block';
      imgEl.src = item.src;
      imgEl.alt = item.name || '';
    }
  }

  function stepLightbox(delta) {
    if (!lightboxState.isOpen || lightboxState.items.length <= 1) return;
    const len = lightboxState.items.length;
    lightboxState.index = (lightboxState.index + delta + len) % len;
    renderLightboxCurrentItem();
  }

  // Bind Lightbox UI controls
  if (el('btnLightboxClose')) el('btnLightboxClose').addEventListener('click', closeLightbox);
  if (el('btnLightboxPrev')) el('btnLightboxPrev').addEventListener('click', () => stepLightbox(-1));
  if (el('btnLightboxNext')) el('btnLightboxNext').addEventListener('click', () => stepLightbox(1));
  if (el('btnLightboxZoom')) {
    el('btnLightboxZoom').addEventListener('click', () => {
      applyLightboxZoom(lightboxState.zoomScale > 1.01 ? 1 : 1.75);
    });
  }
  if (el('lightboxImg')) {
    el('lightboxImg').addEventListener('click', (ev) => {
      ev.stopPropagation();
      applyLightboxZoom(lightboxState.zoomScale > 1.01 ? 1 : 1.75);
    });
  }
  if (el('lightboxStage')) {
    el('lightboxStage').addEventListener('click', (ev) => {
      if (ev.target === el('lightboxStage') || ev.target === el('lightboxImgWrap')) {
        closeLightbox();
      }
    });
    el('lightboxStage').addEventListener('wheel', (ev) => {
      if (!lightboxState.isOpen) return;
      ev.preventDefault();
      const delta = ev.deltaY < 0 ? 0.25 : -0.25;
      applyLightboxZoom(lightboxState.zoomScale + delta);
    }, { passive: false });
  }
  if (el('btnLightboxOpenExt')) {
    el('btnLightboxOpenExt').addEventListener('click', () => {
      const item = lightboxState.items[lightboxState.index];
      if (item && item.kind === 'local') {
        host({ type: 'open_local_file', path: item.src, revealInExplorer: false });
      }
    });
  }
  if (el('btnLightboxReveal')) {
    el('btnLightboxReveal').addEventListener('click', () => {
      const item = lightboxState.items[lightboxState.index];
      if (item && item.kind === 'local') {
        host({ type: 'open_local_file', path: item.src, revealInExplorer: true });
      }
    });
  }

  function extractNativeImageItem(contentBlock) {
    if (!contentBlock || typeof contentBlock !== 'object') return null;
    if (contentBlock.type !== 'image') return null;
    if (contentBlock.data && typeof contentBlock.data === 'string') {
      const mime = String(contentBlock.mimeType || 'image/png').toLowerCase();
      if (!/^image\/(?:png|jpeg|jpg|webp|gif|bmp)$/.test(mime)) return null;
      const ext = mime.split('/')[1] === 'jpeg' ? 'jpg' : mime.split('/')[1];
      return {
        src: `data:${mime};base64,${contentBlock.data.replace(/\s+/g, '')}`,
        kind: 'direct',
        name: contentBlock.name || `image.${ext}`,
        alt: contentBlock.name || 'image'
      };
    }
    if (contentBlock.uri && typeof contentBlock.uri === 'string') {
      const uri = contentBlock.uri.trim();
      if (isLocalFileUrl(uri)) {
        const norm = normalizeLocalPath(uri);
        return {
          src: norm,
          kind: 'local',
          name: contentBlock.name || getFilenameFromPath(norm),
          alt: contentBlock.name || getFilenameFromPath(norm)
        };
      }
      if (/^https?:\/\//i.test(uri)) {
        return {
          src: uri,
          kind: 'direct',
          name: contentBlock.name || getFilenameFromPath(uri),
          alt: contentBlock.name || getFilenameFromPath(uri)
        };
      }
    }
    return null;
  }

  // Smart scroll-lock helpers
  function isNearBottom(stream) {
    return (stream.scrollHeight - stream.scrollTop - stream.clientHeight) <= SCROLL_BOTTOM_THRESHOLD;
  }

  function updateScrollBottomButton() {
    const btn = el('btnScrollBottom');
    const stream = el('chatStream');
    if (!btn || !stream) return;
    btn.classList.toggle('visible', !isNearBottom(stream));
  }

  function scrollToBottom(force) {
    const stream = el('chatStream');
    if (!stream) return;
    if (force || state.autoScrollEnabled) {
      stream.scrollTop = stream.scrollHeight;
      state.autoScrollEnabled = true;
    }
    updateScrollBottomButton();
  }

  const choices = window.AcpChoices;
  let turnHasChoices = false;

  function answerChoice(text, send, settle) {
    if (!send) {
      const input = el('promptInput');
      input.value = text;
      input.focus();
      input.dispatchEvent(new Event('input', { bubbles: true }));
      return;
    }
    if (!state.connected || state.busy) {
      showToast(state.busy ? '请等待当前回复完成' : '请先连接 Agent');
      return;
    }
    settle();
    sendPrompt(text);
  }

  function renderAssistant(node, entry, streaming) {
    let count = 0;
    node.innerHTML = renderRichContent(entry.text || '', (body, closed) => {
      if (!closed) return '<small>正在接收方案…</small>';
      const model = choices.parse(body);
      if (!model) return '<small>无法解析方案，请让 Agent 重新提供选项。</small>';
      if (!entry.choices) entry.choices = [];
      if (!entry.choices[count]) entry.choices.push(model);
      count++;
      return '';
    });
    if (entry.choices?.length) {
      if (streaming) turnHasChoices = true;
      // Streaming replaces only the prose. Preserve focus and edits on existing cards.
      const mounted = node.parentNode.querySelectorAll('.choice-card').length;
      entry.choices.slice(mounted).forEach(model => choices.mount(node.parentNode, model, answerChoice));
    }
  }

  function finishChoices() {
    if (state.assistantRenderRaf !== null) {
      cancelAnimationFrame(state.assistantRenderRaf);
      flushAssistantRender();
    }
    const entry = state.activeAssistantEntry;
    if (turnHasChoices || !entry) return;
    const model = choices.proposal(entry.text);
    if (model) {
      entry.choices = [model];
      choices.mount(state.activeAssistantEl.parentNode, model, answerChoice);
      scrollToBottom(false);
    }
  }

  function flushAssistantRender() {
    state.assistantRenderRaf = null;
    if (state.activeAssistantEl) {
      renderAssistant(state.activeAssistantEl, state.activeAssistantEntry, true);
      hydrateChatImages(state.activeAssistantEl);
      updateContextUsageGauge();
      scrollToBottom(false);
    }
  }

  function scheduleAssistantRender() {
    if (state.assistantRenderRaf !== null) return;
    state.assistantRenderRaf = requestAnimationFrame(flushAssistantRender);
  }

  function finalizeActiveProcessGroup() {
    const pg = state.activeProcessGroup;
    if (!pg) return;
    updateProcessGroupHeader(pg, true);
    state.activeProcessGroup = null;
    state.activeThoughtEl = null;
    state.activeThoughtText = '';
  }

  function resetStreamingTurnPointers() {
    if (state.assistantRenderRaf !== null) {
      cancelAnimationFrame(state.assistantRenderRaf);
      flushAssistantRender();
    }
    finalizeActiveProcessGroup();
    turnHasChoices = false;
    state.activeAssistantEl = null;
    state.activeAssistantText = '';
    state.activeAssistantEntry = null;
    state.activeThoughtEl = null;
    state.activeThoughtText = '';
    state.planCardEl = null;
    state.activePlanEntry = null;
  }

  function showToast(text) {
    if (!text) return;
    const t = el('toastBanner');
    t.textContent = text;
    t.style.display = 'block';
    clearTimeout(t._timer);
    t._timer = setTimeout(() => { t.style.display = 'none'; }, 2400);
  }

  const sysLightQuery = window.matchMedia ? window.matchMedia('(prefers-color-scheme: light)') : null;
  if (sysLightQuery && sysLightQuery.addEventListener) {
    sysLightQuery.addEventListener('change', () => {
      if (state.settings && state.settings.themeMode === 'system') {
        applyThemeMode('system');
      }
    });
  }

  function applyThemeMode(mode) {
    const m = mode || (state.settings && state.settings.themeMode) || 'dark';
    const isLight = m === 'light' || (m === 'system' && sysLightQuery && sysLightQuery.matches);
    document.documentElement.setAttribute('data-theme', isLight ? 'light' : 'dark');
    const btn = el('btnThemeToggle');
    if (btn) {
      const iconName = m === 'light' ? 'sun' : (m === 'system' ? 'monitor' : 'moon');
      btn.innerHTML = icon(iconName, 14);
      const label = m === 'light' ? '浅色模式' : (m === 'system' ? '跟随系统' : '深色模式');
      btn.title = `当前颜色：${label}（点击切换 深色 / 浅色 / 跟随系统）`;
      btn.setAttribute('aria-label', btn.title);
    }
  }

  function hexToRgba(hex, alpha) {
    const h = String(hex || '#22c55e').replace('#', '');
    if (h.length !== 6) return `rgba(34, 197, 94, ${alpha})`;
    const r = parseInt(h.slice(0, 2), 16) || 34;
    const g = parseInt(h.slice(2, 4), 16) || 197;
    const b = parseInt(h.slice(4, 6), 16) || 94;
    return `rgba(${r}, ${g}, ${b}, ${alpha})`;
  }

  function getSessionGroupById(gid) {
    if (!gid) return null;
    const groups = (state.memoryState && state.memoryState.groups) || [];
    return groups.find(g => g.id === gid) || null;
  }

  function scheduleSaveConversation(immediate) {
    if (!state.activeConv || !state.activeConv.id) return;
    const conversation = state.activeConv;
    clearTimeout(state.saveTimer);
    state.saveTimer = null;
    if (immediate) {
      host({ type: 'save_conversation_snapshot', conversation: state.activeConv });
    } else {
      state.saveTimer = setTimeout(() => {
        state.saveTimer = null;
        host({ type: 'save_conversation_snapshot', conversation });
      }, state.busy ? 5000 : 1200);
    }
  }

  function openQuickModal(opts) {
    el('quickModalTitle').textContent = opts.title || '编辑';
    const colRow = el('quickModalColorRow');
    const colSw = el('quickModalSwatches');
    const inp = el('quickModalInput');
    const ta = el('quickModalTextarea');

    if (opts.showColorPicker) {
      state.modalPickedColor = opts.initialColor || GROUP_COLORS[0];
      colSw.innerHTML = '';
      GROUP_COLORS.forEach(col => {
        const sw = document.createElement('button');
        sw.type = 'button';
        sw.className = 'color-swatch' + (col.toLowerCase() === state.modalPickedColor.toLowerCase() ? ' selected' : '');
        sw.style.background = col;
        sw.setAttribute('aria-label', `选择颜色 ${col}`);
        sw.addEventListener('click', () => {
          state.modalPickedColor = col;
          Array.from(colSw.children).forEach(ch => ch.classList.remove('selected'));
          sw.classList.add('selected');
        });
        colSw.appendChild(sw);
      });
      colRow.style.display = 'flex';
    } else {
      colRow.style.display = 'none';
    }

    if (opts.multiline) {
      inp.style.display = 'none';
      ta.style.display = 'block';
      ta.value = opts.initialValue || '';
    } else {
      ta.style.display = 'none';
      inp.style.display = 'block';
      inp.value = opts.initialValue || '';
    }

    state.modalCallback = () => {
      const val = (opts.multiline ? ta.value : inp.value).trim();
      if (!val) return;
      el('quickModal').classList.remove('open');
      if (opts.onConfirm) opts.onConfirm(val, state.modalPickedColor);
    };

    el('quickModal').classList.add('open');
    setTimeout(() => {
      const targetInput = opts.multiline ? ta : inp;
      targetInput.focus();
      if (!opts.multiline && targetInput.select) targetInput.select();
    }, 30);
  }

  function compactOneLine(raw, maxLen) {
    const clean = String(raw || '').replace(/\s+/g, ' ').trim();
    if (!maxLen || clean.length <= maxLen) return clean;
    return clean.slice(0, maxLen) + '…';
  }

  function ensureActiveProcessGroup(existingEntryObj) {
    if (state.activeProcessGroup && !existingEntryObj) return state.activeProcessGroup;
    removeWelcomeCardIfPresent();
    const root = document.createElement('details');
    root.className = 'process-group';
    root.innerHTML =
      `<summary class="pg-summary">` +
        `<span class="pg-left"><span class="pg-icon running">${icon('clock', 13)}</span><span class="pg-label">正在思考与调用工具...</span></span>` +
        `<span class="pg-toggle-hint"></span>` +
      `</summary>` +
      `<div class="pg-items"></div>`;
    el('chatStream').appendChild(root);

    let entryObj = existingEntryObj;
    if (!entryObj) {
      entryObj = { kind: 'process', hasThought: false, thoughtText: '', tools: [] };
      if (state.activeConv && Array.isArray(state.activeConv.entries)) {
        state.activeConv.entries.push(entryObj);
      }
    }

    const pg = {
      root,
      itemsEl: root.querySelector('.pg-items'),
      iconEl: root.querySelector('.pg-icon'),
      labelEl: root.querySelector('.pg-label'),
      hasThought: !!entryObj.hasThought,
      toolIds: [],
      latestTitle: '',
      entryObj
    };
    if (!existingEntryObj) state.activeProcessGroup = pg;
    return pg;
  }

  function removeWelcomeCardIfPresent() {
    const wc = el('chatStream').querySelector('.welcome-card');
    if (wc) wc.remove();
  }

  function updateProcessGroupHeader(pg, forceSettled) {
    if (!pg) return;
    const totalTools = pg.toolIds.length;
    let runningCount = 0;
    let failedCount = 0;
    let completedCount = 0;
    pg.toolIds.forEach(id => {
      const c = state.toolCards[id];
      if (!c) return;
      if (c.status === 'failed') failedCount++;
      else if (c.status === 'completed') completedCount++;
      else runningCount++;
    });

    pg.iconEl.classList.remove('running', 'ok', 'warn');
    if (!forceSettled && runningCount > 0) {
      pg.iconEl.innerHTML = icon('clock', 13);
      pg.iconEl.classList.add('running');
      const stepHint = pg.latestTitle ? ` · ${compactOneLine(pg.latestTitle, 42)}` : '';
      pg.labelEl.textContent = `执行中 (${completedCount}/${totalTools} 步)${stepHint}`;
    } else if (failedCount > 0) {
      pg.iconEl.innerHTML = icon('alertTriangle', 13);
      pg.iconEl.classList.add('warn');
      pg.labelEl.textContent = `执行过程 · 共 ${totalTools} 步工具调用 (${failedCount} 步失败)`;
    } else if (totalTools > 0) {
      pg.iconEl.innerHTML = icon('checkCircle', 13);
      pg.iconEl.classList.add('ok');
      pg.labelEl.textContent = `已折叠 ${totalTools} 步工具调用${pg.hasThought ? '与思考过程' : ''}`;
    } else if (pg.hasThought) {
      pg.iconEl.innerHTML = forceSettled ? icon('brain', 13) : icon('clock', 13);
      if (!forceSettled) pg.iconEl.classList.add('running');
      pg.labelEl.textContent = forceSettled ? '思考推理过程（已折叠）' : '正在思考推理...';
    }
  }

  function closeTabContextMenu() {
    const m = el('tabContextMenu');
    if (m) m.classList.remove('open');
  }

  const POPOVER_BUTTON_MAP = {
    plusPopover: 'btnPlusMenu',
    permPopover: 'btnPermMenu',
    modelPopover: 'btnModelMenu',
    ctxUsagePopover: 'statusRingWrap',
    obsHistoryPopover: 'btnObsHistory'
  };

  function syncPopoverExpandedStates() {
    Object.keys(POPOVER_BUTTON_MAP).forEach((pid) => {
      const pop = el(pid);
      const btn = el(POPOVER_BUTTON_MAP[pid]);
      if (btn) btn.setAttribute('aria-expanded', pop && pop.classList.contains('open') ? 'true' : 'false');
    });
    const histBtn = el('btnObsHistory');
    if (histBtn) histBtn.classList.toggle('active', el('obsHistoryPopover').classList.contains('open'));
  }

  function closeAllComposerPopovers(exceptId) {
    closeCompletion();
    closeTabContextMenu();
    Object.keys(POPOVER_BUTTON_MAP).forEach(pid => {
      if (pid !== exceptId) {
        const node = el(pid);
        if (node) node.classList.remove('open');
      }
    });
    syncPopoverExpandedStates();
  }

  function toggleComposerPopover(targetId) {
    const node = el(targetId);
    if (!node) return;
    const willOpen = !node.classList.contains('open');
    closeAllComposerPopovers(targetId);
    if (willOpen) {
      if (targetId === 'permPopover') renderPermPopover();
      else if (targetId === 'modelPopover') renderModelPopover();
      else if (targetId === 'ctxUsagePopover') updateContextUsageGauge();
      else if (targetId === 'obsHistoryPopover') renderObsHistoryPopover();
      node.classList.add('open');
    } else {
      node.classList.remove('open');
    }
    syncPopoverExpandedStates();
  }

  function estimateTextTokens(str) {
    if (!str) return 0;
    const s = String(str);
    let cjk = 0;
    for (let i = 0; i < s.length; i++) {
      const code = s.charCodeAt(i);
      if (code >= 0x2E80 && code <= 0x9FFF) cjk++;
    }
    return Math.ceil(cjk * 0.68 + (s.length - cjk) / 3.6);
  }

  function inferModelContextWindowLimit() {
    if (state.activeConv && state.activeConv.contextNativeSize > 0) return state.activeConv.contextNativeSize;
    let activeModelId = '';
    const modelCfg = findConfigOpt('model');
    if (modelCfg && modelCfg.currentValue) activeModelId = String(modelCfg.currentValue).toLowerCase();
    else if (state.sessionModels && state.sessionModels.currentModelId) activeModelId = String(state.sessionModels.currentModelId).toLowerCase();
    if (activeModelId.includes('gemini') || activeModelId.includes('orchestrator')) return 1048576;
    if (activeModelId.includes('claude')) return 200000;
    return 200000;
  }

  function formatCompactTokens(n) {
    const num = Math.max(0, Math.round(Number(n) || 0));
    if (num >= 1000000) return (num / 1000000).toFixed(num % 1000000 === 0 ? 0 : 1) + 'M';
    if (num >= 1000) return (num / 1000).toFixed(num >= 100000 ? 0 : 1) + 'k';
    return String(num);
  }

  function ingestNativeUsagePayload(obj) {
    if (!obj || typeof obj !== 'object' || !state.activeConv) return;
    let cand = obj;
    if (obj.antigravity && obj.antigravity.turnUsage) cand = obj.antigravity.turnUsage;
    else if (obj.turnUsage) cand = obj.turnUsage;
    else if (obj.contextWindowUsage) cand = obj.contextWindowUsage;

    const used = Number(cand.used ?? cand.usedTokens ?? cand.contextTokens ?? cand.totalTokens ?? cand.inputTokens ?? 0);
    const size = Number(cand.size ?? cand.contextWindowSize ?? cand.maxTokens ?? cand.limit ?? 0);
    if (used > 0) state.activeConv.contextNativeUsed = used;
    if (size > 0) state.activeConv.contextNativeSize = size;
    updateContextUsageGauge();
  }

  const tokenCache = new WeakMap();
  function cachedTokens(obj, text, thought) {
    const old = tokenCache.get(obj);
    if (old && old.text === text && old.thought === thought) return old.count;
    const count = estimateTextTokens(text) + estimateTextTokens(thought);
    tokenCache.set(obj, { text, thought, count });
    return count;
  }

  function updateContextUsageGauge() {
    const maxTokens = Math.max(1000, inferModelContextWindowLimit());
    const entries = (state.activeConv && Array.isArray(state.activeConv.entries)) ? state.activeConv.entries : [];
    let histTokens = entries.length > 0 ? 320 : 0;
    if (!(Number(state.activeConv?.contextNativeUsed) > 0)) entries.forEach(e => {
      if (!e) return;
      histTokens += cachedTokens(e, e.text, e.thoughtText);
      if (Array.isArray(e.tools)) {
        e.tools.forEach(t => {
          const old = tokenCache.get(t);
          if (!old || old.title !== t.title || old.body !== t.body) {
            tokenCache.set(t, { title: t.title, body: t.body,
              count: estimateTextTokens((t.title || '') + '\n' + (t.body || '')) });
          }
          histTokens += tokenCache.get(t).count;
        });
      }
    });

    let pendingTokens = estimateTextTokens(el('promptInput') ? el('promptInput').value : '');
    const attachOn = el('chkAttachSelection') && el('chkAttachSelection').checked;
    if (attachOn && state.selection && Array.isArray(state.selection.selections) && state.selection.selections.length > 0) {
      pendingTokens += estimateTextTokens(JSON.stringify(state.selection));
    }

    const nativeUsed = (state.activeConv && Number(state.activeConv.contextNativeUsed)) || 0;
    const isNative = nativeUsed > 0;
    const totalUsed = isNative ? (nativeUsed + pendingTokens) : (histTokens + pendingTokens);
    const ratio = Math.max(0, Math.min(1, totalUsed / maxTokens));
    const pct = ratio * 100;
    const hoverPct = totalUsed === 0 ? '0%' : (pct < 0.1 ? '<0.1%' : `${pct.toFixed(1)}%`);

    const circ = 53.41;
    const visualRatio = totalUsed > 0 ? Math.max(0.035, ratio) : 0;
    const arc = el('ctxRingArc');
    if (arc) {
      arc.setAttribute('stroke-dashoffset', (circ * (1 - visualRatio)).toFixed(2));
      arc.classList.toggle('warn', ratio >= 0.65 && ratio < 0.85);
      arc.classList.toggle('crit', ratio >= 0.85);
    }

    state.ctxHoverText = `上下文占用率 ${hoverPct} (${formatCompactTokens(totalUsed)} / ${formatCompactTokens(maxTokens)})`;
    const hoverTip = el('ctxHoverTooltip');
    if (hoverTip && hoverTip.style.display === 'block') hoverTip.textContent = state.ctxHoverText;

    el('ctxPctBadge').textContent = hoverPct;
    const barFill = el('ctxBarFill');
    barFill.style.width = `${Math.min(100, pct).toFixed(1)}%`;
    barFill.style.background = ratio >= 0.85 ? 'var(--danger)' : (ratio >= 0.65 ? 'var(--warning)' : 'var(--accent)');
    el('ctxTokenSummary').textContent = `${formatCompactTokens(totalUsed)} / ${formatCompactTokens(maxTokens)} tokens`;
    el('ctxSourceTag').textContent = isNative ? 'ACP 实时计量' : '实时估算';
    el('ctxHistTokens').textContent = formatCompactTokens(isNative ? nativeUsed : histTokens);
    el('ctxPendingTokens').textContent = formatCompactTokens(pendingTokens);
  }

  function updateConnectionUi(info) {
    if (info && info.sessionId) {
      state.lastConnInfo = info;
      if (info.modes !== undefined) state.sessionModes = info.modes;
      if (info.models !== undefined) state.sessionModels = info.models;
      if (info.configOptions !== undefined) state.configOptions = info.configOptions;
    }
    const dot = el('statusDot');
    const btn = el('btnConnect');
    const sendBtn = el('btnSend');
    const newSessBtn = el('btnNewSession');
    dot.className = 'status-dot' + (state.connecting ? ' connecting' : (state.connected ? ' connected' : ''));

    if (state.connecting) {
      btn.textContent = '连接中...';
      btn.disabled = true;
      sendBtn.disabled = true;
      newSessBtn.disabled = false;
      el('sessionMeta').textContent = (info && info.autoLabel) ? info.autoLabel : '正在连接上次 CLI...';
    } else if (state.connected) {
      btn.textContent = '断开';
      btn.className = 'danger';
      btn.disabled = false;
      sendBtn.disabled = state.busy;
      newSessBtn.disabled = state.busy;
      const eff = info || state.lastConnInfo;
      if (eff && eff.sessionId) {
        const mcpTag = eff.mcpCount > 0 ? ` · MCP×${eff.mcpCount}` : '';
        const resumeTag = eff.resumedNativeSession ? ' · 已续接' : '';
        el('sessionMeta').textContent = `${eff.agentName || 'ACP Agent'} ${eff.agentVersion || ''}${resumeTag}${mcpTag}`;
      }
    } else {
      btn.textContent = '请入 CLI';
      btn.className = 'primary';
      btn.disabled = false;
      sendBtn.disabled = true;
      newSessBtn.disabled = false;
      el('sessionMeta').textContent = (info && info.reason) ? `未连接：${info.reason}` : '未连接外部 ACP CLI 工具';
    }
    updateShieldAndModelToolbarUi();
  }

  function findConfigOpt(id) {
    if (!Array.isArray(state.configOptions)) return null;
    return state.configOptions.find(o => o && (o.id === id || o.category === id)) || null;
  }

  function formatCompactModelDisplayName(rawName) {
    if (!rawName) return '';
    return String(rawName)
      .replace(/\s*\(XHigh\)\s*$/i, ' 超高')
      .replace(/\s*\(Extra\)\s*$/i, ' 超高')
      .replace(/\s*\(High\)\s*$/i, ' 高')
      .replace(/\s*\(Medium\)\s*$/i, ' 中')
      .replace(/\s*\(Low\)\s*$/i, ' 低');
  }

  function updateShieldAndModelToolbarUi() {
    const permBtn = el('btnPermMenu');
    const isBypass = !state.settings || state.settings.autoApprovePermissions !== false;
    const modeOpt = findConfigOpt('mode');
    const curModeId = (modeOpt && modeOpt.currentValue) || (state.sessionModes && state.sessionModes.currentModeId) || 'default';

    permBtn.classList.remove('perm-bypass', 'perm-plan');
    if (curModeId === 'plan' && !isBypass) {
      permBtn.classList.add('perm-plan');
      permBtn.title = '当前模式：Plan 仅规划模式（点击切换权限与模式）';
    } else if (isBypass) {
      permBtn.classList.add('perm-bypass');
      permBtn.title = '当前权限：完全免审批自动放行（点击切换权限与模式）';
    } else {
      permBtn.title = `当前权限：按 Agent 模式审批 (${curModeId})`;
    }

    const lblEl = el('modelBtnLabel');
    if (!state.connected) {
      if (state.connecting) lblEl.textContent = '连接中...';
      else {
        const activeProf = state.settings && Array.isArray(state.settings.profiles)
          ? state.settings.profiles.find(p => p.id === state.settings.activeProfileId)
          : null;
        lblEl.textContent = activeProf ? activeProf.name.split('(')[0].trim() : '未连接模型';
      }
      return;
    }

    const modelCfg = findConfigOpt('model');
    const thoughtCfg = findConfigOpt('thought_level');
    if (modelCfg && Array.isArray(modelCfg.options)) {
      const curM = modelCfg.options.find(o => o.value === modelCfg.currentValue) || modelCfg.options[0];
      let text = curM ? (curM.name || curM.value) : (modelCfg.currentValue || 'Model');
      if (thoughtCfg && thoughtCfg.currentValue) {
        const cnLvl = THOUGHT_CN[String(thoughtCfg.currentValue).toLowerCase()] || thoughtCfg.currentValue;
        text += ' ' + cnLvl;
      }
      lblEl.textContent = text;
    } else if (state.sessionModels && Array.isArray(state.sessionModels.availableModels) && state.sessionModels.availableModels.length > 0) {
      const curId = state.sessionModels.currentModelId;
      const found = state.sessionModels.availableModels.find(m => m.modelId === curId) || state.sessionModels.availableModels[0];
      lblEl.textContent = formatCompactModelDisplayName(found.name || found.modelId);
    } else {
      lblEl.textContent = (state.lastConnInfo && state.lastConnInfo.agentName) || '已连接 CLI';
    }
    updateContextUsageGauge();
  }

  function renderPermPopover() {
    const isBypass = !state.settings || state.settings.autoApprovePermissions !== false;
    el('btnPermAutoBypass').classList.toggle('active', isBypass);
    el('btnPermManualAsk').classList.toggle('active', !isBypass);
    el('chkMarkBypass').innerHTML = isBypass ? icon('check', 13) : '';
    el('chkMarkManual').innerHTML = !isBypass ? icon('check', 13) : '';

    const modeCfg = findConfigOpt('mode');
    let modes = [];
    let curMode = 'default';
    let useConfigApi = false;

    if (modeCfg && Array.isArray(modeCfg.options) && modeCfg.options.length > 0) {
      modes = modeCfg.options.map(o => ({ id: o.value, name: o.name || o.value, desc: o.description || '' }));
      curMode = modeCfg.currentValue || 'default';
      useConfigApi = true;
    } else if (state.sessionModes && Array.isArray(state.sessionModes.availableModes) && state.sessionModes.availableModes.length > 0) {
      modes = state.sessionModes.availableModes.map(m => ({ id: m.id, name: m.name || m.id, desc: m.description || '' }));
      curMode = state.sessionModes.currentModeId || 'default';
    }

    const sec = el('permModesSection');
    const list = el('permModesList');
    list.innerHTML = '';
    if (!state.connected || modes.length === 0) { sec.style.display = 'none'; return; }

    sec.style.display = 'flex';
    modes.forEach(m => {
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'pop-item' + (m.id === curMode ? ' active' : '');
      btn.innerHTML =
        `<div><div>${escapeHtml(m.name)}</div>${m.desc ? `<span class="pop-item-sub">${escapeHtml(m.desc)}</span>` : ''}</div>` +
        `<span>${m.id === curMode ? icon('check', 13) : ''}</span>`;
      btn.addEventListener('click', () => {
        if (useConfigApi) {
          modeCfg.currentValue = m.id;
          host({ type: 'set_config_option', configId: 'mode', value: m.id });
        } else {
          if (state.sessionModes) state.sessionModes.currentModeId = m.id;
          host({ type: 'set_mode', modeId: m.id });
        }
        updateShieldAndModelToolbarUi();
        renderPermPopover();
      });
      list.appendChild(btn);
    });
  }

  function renderModelPopover() {
    const list = el('modelOptionsList');
    const tlSec = el('thoughtLevelSection');
    const tlBar = el('thoughtLevelBar');
    list.innerHTML = '';
    tlBar.innerHTML = '';

    if (!state.connected) {
      tlSec.style.display = 'none';
      const btn = document.createElement('button');
      btn.type = 'button';
      btn.className = 'pop-item';
      btn.innerHTML = `<span>当前尚未连接 CLI，点击立即请入连接</span>${iconSpan('arrowUp', 13)}`;
      btn.addEventListener('click', () => {
        closeAllComposerPopovers();
        el('btnConnect').click();
      });
      list.appendChild(btn);
      return;
    }

    const modelCfg = findConfigOpt('model');
    const thoughtCfg = findConfigOpt('thought_level');

    if (modelCfg && Array.isArray(modelCfg.options) && modelCfg.options.length > 0) {
      modelCfg.options.forEach(opt => {
        const isCur = opt.value === modelCfg.currentValue;
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'pop-item' + (isCur ? ' active' : '');
        btn.innerHTML = `<span>${escapeHtml(opt.name || opt.value)}</span><span>${isCur ? icon('check', 13) : ''}</span>`;
        btn.addEventListener('click', () => {
          modelCfg.currentValue = opt.value;
          updateShieldAndModelToolbarUi();
          renderModelPopover();
          host({ type: 'set_config_option', configId: modelCfg.id || 'model', value: opt.value });
        });
        list.appendChild(btn);
      });

      if (thoughtCfg && Array.isArray(thoughtCfg.options) && thoughtCfg.options.length > 0) {
        tlSec.style.display = 'flex';
        thoughtCfg.options.forEach(tOpt => {
          const isCurT = tOpt.value === thoughtCfg.currentValue;
          const b = document.createElement('button');
          b.type = 'button';
          b.className = 'thought-seg-btn' + (isCurT ? ' active' : '');
          b.textContent = THOUGHT_CN[String(tOpt.value).toLowerCase()] || tOpt.name || tOpt.value;
          b.title = tOpt.name || tOpt.value;
          b.addEventListener('click', () => {
            thoughtCfg.currentValue = tOpt.value;
            updateShieldAndModelToolbarUi();
            renderModelPopover();
            host({ type: 'set_config_option', configId: thoughtCfg.id || 'thought_level', value: tOpt.value });
          });
          tlBar.appendChild(b);
        });
      } else {
        tlSec.style.display = 'none';
      }
      return;
    }

    tlSec.style.display = 'none';
    if (state.sessionModels && Array.isArray(state.sessionModels.availableModels) && state.sessionModels.availableModels.length > 0) {
      const curId = state.sessionModels.currentModelId;
      state.sessionModels.availableModels.forEach(m => {
        const isCur = m.modelId === curId;
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'pop-item' + (isCur ? ' active' : '');
        btn.innerHTML = `<span>${escapeHtml(formatCompactModelDisplayName(m.name || m.modelId))}</span><span>${isCur ? icon('check', 13) : ''}</span>`;
        btn.addEventListener('click', () => {
          state.sessionModels.currentModelId = m.modelId;
          updateShieldAndModelToolbarUi();
          closeAllComposerPopovers();
          host({ type: 'set_model', modelId: m.modelId });
        });
        list.appendChild(btn);
      });
    } else {
      list.innerHTML = '<div style="font-size:11px;color:var(--text-muted);padding:8px;">当前连接的 CLI 未暴露可切换模型列表（由 CLI 内部配置决定）。</div>';
    }
  }

  function normalizeBusySendMode(mode) {
    return String(mode || '').toLowerCase() === 'interrupt' ? 'interrupt' : 'queue';
  }

  function getStoredBusySendMode() {
    try {
      const saved = window.localStorage ? window.localStorage.getItem(BUSY_SEND_MODE_KEY) : null;
      return saved ? normalizeBusySendMode(saved) : 'queue';
    } catch (_) {
      return 'queue';
    }
  }

  function getActiveConvKey() {
    return (state.activeConv && state.activeConv.id) ? String(state.activeConv.id) : '__default__';
  }

  function getQueueForConv(convKey) {
    const key = convKey || getActiveConvKey();
    if (!Array.isArray(state.promptQueues[key])) state.promptQueues[key] = [];
    return state.promptQueues[key];
  }

  function hasComposerContent() {
    const box = el('promptInput');
    if (box && box.value.trim().length > 0) return true;
    return webLinks.length > 0 || composerImages.length > 0;
  }

  function updateComposerActionButtons() {
    const sendBtn = el('btnSend');
    const cancelBtn = el('btnCancel');
    const box = el('promptInput');
    if (box) box.disabled = false;

    const isBusy = !!state.busy;
    const mode = normalizeBusySendMode(state.busySendMode);
    if (cancelBtn) cancelBtn.style.display = isBusy ? 'inline-flex' : 'none';
    if (sendBtn) {
      sendBtn.classList.remove('mode-queue', 'mode-interrupt');
      if (isBusy) {
        const ready = state.connected && hasComposerContent();
        sendBtn.style.display = 'inline-flex';
        sendBtn.disabled = !ready;
        sendBtn.classList.add(mode === 'interrupt' ? 'mode-interrupt' : 'mode-queue');
        sendBtn.title = mode === 'interrupt'
          ? '打断并立即发送 (Enter) · Alt+Enter 加入队列'
          : '加入待发队列 (Enter) · Alt+Enter 立即打断发送';
        sendBtn.setAttribute('aria-label', mode === 'interrupt' ? '打断并发送' : '加入待发队列');
      } else {
        sendBtn.style.display = 'inline-flex';
        sendBtn.disabled = !state.connected;
        sendBtn.title = '发送 (Enter)';
        sendBtn.setAttribute('aria-label', '发送消息');
      }
    }
  }

  function applyBusySendMode(mode, persist) {
    const normalized = normalizeBusySendMode(mode);
    state.busySendMode = normalized;
    const pill = el('btnBusySendMode');
    if (pill) {
      pill.classList.remove('mode-queue', 'mode-interrupt');
      pill.classList.add(normalized === 'interrupt' ? 'mode-interrupt' : 'mode-queue');
      pill.title = BUSY_MODE_TOOLTIPS[normalized];
      const lbl = el('busySendModeLabel');
      if (lbl) lbl.textContent = normalized === 'interrupt' ? '打断' : '队列';
      const ic = el('busySendModeIcon');
      if (ic) ic.innerHTML = icon(normalized === 'interrupt' ? 'zap' : 'queue', 12);
    }
    const sel = el('cfgBusySendMode');
    if (sel && sel.value !== normalized) sel.value = normalized;
    if (state.settings) state.settings.busySendMode = normalized;
    updateComposerActionButtons();
    if (persist) {
      try { if (window.localStorage) window.localStorage.setItem(BUSY_SEND_MODE_KEY, normalized); } catch (_) {}
      host({ type: 'set_busy_send_mode', mode: normalized });
    }
  }

  function renderPromptQueueBar() {
    const bar = el('promptQueueBar');
    const list = el('promptQueueList');
    const title = el('promptQueueTitle');
    const pausedBadge = el('promptQueuePausedBadge');
    const clearBtn = el('btnClearQueue');
    if (!bar || !list) return;

    const convKey = getActiveConvKey();
    const queue = getQueueForConv(convKey);
    if (queue.length === 0) {
      bar.hidden = true;
      list.replaceChildren();
      if (pausedBadge) pausedBadge.hidden = true;
      if (clearBtn) clearBtn.hidden = true;
      return;
    }

    bar.hidden = false;
    if (title) title.textContent = `待发队列 (${queue.length})`;
    if (pausedBadge) pausedBadge.hidden = !state.queuePausedByConv[convKey];
    if (clearBtn) clearBtn.hidden = queue.length <= 1;

    list.replaceChildren();
    queue.forEach((item, idx) => {
      const row = document.createElement('div');
      row.className = 'prompt-queue-item';
      row.setAttribute('data-queue-id', item.id);

      const attachCount = (item.mentionedItems ? item.mentionedItems.length : 0) +
        (item.webLinks ? item.webLinks.length : 0) +
        (item.skillReferences ? item.skillReferences.length : 0);
      const preview = (item.text || '').replace(/\s+/g, ' ').trim() || '[仅附件]';

      row.innerHTML =
        `<span class="pq-index">#${idx + 1}</span>` +
        `<span class="pq-text" title="${escapeHtml(item.text || '')}">${escapeHtml(preview)}</span>` +
        (attachCount > 0 ? `<span class="pq-meta">${attachCount} 附件</span>` : '') +
        (item.images.length ? `<span class="pq-meta pq-images">${icon('image', 12)} ${item.images.length}</span>` : '') +
        `<span class="pq-actions">` +
          `<button type="button" class="pq-btn pq-btn-interrupt" data-pq-act="interrupt" title="立即打断当前回合并发送" aria-label="立即打断发送">${icon('zap', 12)}</button>` +
          `<button type="button" class="pq-btn" data-pq-act="edit" title="移回输入框编辑" aria-label="移回输入框编辑">${icon('edit', 12)}</button>` +
          `<button type="button" class="pq-btn pq-btn-danger" data-pq-act="remove" title="从队列删除" aria-label="从队列删除">${icon('close', 12)}</button>` +
        `</span>`;

      row.querySelector('[data-pq-act="interrupt"]').addEventListener('click', (ev) => {
        ev.stopPropagation();
        const q = getQueueForConv(convKey);
        const pos = q.findIndex(x => x.id === item.id);
        if (pos < 0) return;
        const [picked] = q.splice(pos, 1);
        renderPromptQueueBar();
        if (state.busy) {
          triggerInterruptSend(picked, convKey);
        } else {
          state.queuePausedByConv[convKey] = false;
          dispatchPromptItem(picked, convKey === '__default__' ? '' : convKey);
        }
      });

      row.querySelector('[data-pq-act="edit"]').addEventListener('click', (ev) => {
        ev.stopPropagation();
        if (pendingImages || composerImages.length) return showToast('请先发送或移除当前附图');
        const q = getQueueForConv(convKey);
        const pos = q.findIndex(x => x.id === item.id);
        if (pos < 0) return;
        const [picked] = q.splice(pos, 1);
        restoreQueuedItemToComposer(picked);
        renderPromptQueueBar();
      });

      row.querySelector('[data-pq-act="remove"]').addEventListener('click', (ev) => {
        ev.stopPropagation();
        const q = getQueueForConv(convKey);
        const pos = q.findIndex(x => x.id === item.id);
        if (pos < 0) return;
        q.splice(pos, 1);
        if (q.length === 0) state.queuePausedByConv[convKey] = false;
        renderPromptQueueBar();
      });

      list.appendChild(row);
    });
  }

  function restoreQueuedItemToComposer(item) {
    if (!item) return;
    const box = el('promptInput');
    box.value = item.rawText != null ? item.rawText : (item.text || '');
    composerImages = item.images.slice();
    renderComposerImages();
    references = Array.isArray(item.rawReferences)
      ? item.rawReferences.map(r => ({ ...r }))
      : [];
    webLinks = Array.isArray(item.rawWebLinks)
      ? item.rawWebLinks.map(w => ({ ...w }))
      : (Array.isArray(item.webLinks) ? item.webLinks.map(w => ({ ...w })) : []);
    syncReferences();
    updateComposerActionButtons();
    box.focus();
  }

  function setBusy(isBusy, label) {
    state.busy = isBusy;
    updateComposerActionButtons();
    el('btnNewSession').disabled = isBusy;
    el('turnStateText').textContent = label || (isBusy ? 'CLI Agent 正在处理...' : '就绪');
    updateContextUsageGauge();
    if (!isBusy) resetStreamingTurnPointers();
  }

  function getDocScopeKey(docPath, docTitle) {
    const p = String(docPath || '').trim().toLowerCase();
    if (p) return 'path:' + p;
    const t = String(docTitle || '').trim().toLowerCase();
    if (t) return 'title:' + t;
    return '__global__';
  }

  function getActiveSwDocScope() {
    const sel = state.selection || {};
    const title = (sel.documentTitle || '').trim();
    const path = (sel.documentPath || '').trim();
    return { key: getDocScopeKey(path, title), title: title || '全局未绑定文档', path };
  }

  function getPartSessionGroups(curScope, openPartTabs) {
    const allGroups = (state.memoryState && state.memoryState.groups) || [];
    return allGroups.filter(g => {
      if (!g || !g.id) return false;
      if (openPartTabs && openPartTabs.some(t => t.groupId === g.id)) return true;
      if (curScope.key === '__global__') return true;
      return getDocScopeKey(g.documentPath, g.documentTitle) === curScope.key;
    }).slice().sort((a, b) => String(a.createdAt || '').localeCompare(String(b.createdAt || '')));
  }

  function promptCreateNewSessionGroup(assignConvId) {
    const curScope = getActiveSwDocScope();
    const existingGroups = getPartSessionGroups(curScope, []);
    const defaultName = existingGroups.length === 0 ? 'Group' : `Group ${existingGroups.length + 1}`;
    const defaultColor = GROUP_COLORS[existingGroups.length % GROUP_COLORS.length];
    const docTitleClean = curScope.title === '全局未绑定文档' ? '' : curScope.title;

    openQuickModal({
      title: '新建会话组（编排当前零件对话）',
      initialValue: defaultName,
      showColorPicker: true,
      initialColor: defaultColor,
      onConfirm: (grpName, grpColor) => {
        const newId = 'grp_' + Date.now().toString(36);
        if (assignConvId && state.activeConv && state.activeConv.id === assignConvId) {
          state.activeConv.groupId = newId;
        }
        host({
          type: 'upsert_session_group',
          id: newId,
          name: grpName,
          color: grpColor,
          collapsed: false,
          documentTitle: docTitleClean,
          documentPath: curScope.path || '',
          assignConversationId: assignConvId || ''
        });
      }
    });
  }

  function positionContextMenuAt(menu, anchorEl, clientX, clientY) {
    menu.style.left = '6px';
    menu.style.top = '6px';
    menu.classList.add('open');
    const mRect = menu.getBoundingClientRect();
    const aRect = anchorEl ? anchorEl.getBoundingClientRect() : { top: clientY, bottom: clientY };
    const left = Math.max(6, Math.min(clientX, window.innerWidth - mRect.width - 6));
    let top = aRect.top - mRect.height - 6;
    if (top < 6) top = Math.min(aRect.bottom + 6, window.innerHeight - mRect.height - 6);
    menu.style.left = `${Math.round(left)}px`;
    menu.style.top = `${Math.max(6, Math.round(top))}px`;
  }

  function addCtxMenuItem(menu, iconHtml, label, rightHtml, opts) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.setAttribute('role', 'menuitem');
    btn.className = 'tab-ctx-item' + (opts && opts.danger ? ' danger-item' : '');
    if (opts && opts.disabled) btn.disabled = true;
    btn.innerHTML =
      `<span class="tab-ctx-left"><span class="tab-ctx-icon">${iconHtml}</span><span style="overflow:hidden;text-overflow:ellipsis;white-space:nowrap;max-width:155px;">${escapeHtml(label)}</span></span>` +
      `<span style="font-size:11px;color:var(--text-secondary);display:inline-flex;align-items:center;">${rightHtml || ''}</span>`;
    btn.addEventListener('click', (ev) => {
      ev.stopPropagation();
      if (btn.disabled) return;
      closeTabContextMenu();
      if (opts && opts.onClick) opts.onClick();
    });
    menu.appendChild(btn);
  }

  function addCtxMenuSep(menu) {
    const d = document.createElement('div');
    d.className = 'tab-ctx-sep';
    menu.appendChild(d);
  }

  function openSessionTabContextMenu(ev, tabEl, sess, partGroups) {
    ev.preventDefault();
    ev.stopPropagation();
    closeAllComposerPopovers();

    const menu = el('tabContextMenu');
    menu.innerHTML = '';
    const isCur = state.activeConv && state.activeConv.id === sess.id;
    const showNums = !!(state.settings && state.settings.showTabNumbers);
    const inGroup = !!(sess.groupId && partGroups.some(g => g.id === sess.groupId));

    addCtxMenuItem(menu, icon('edit', 14), 'Rename tab…', '', {
      onClick: () => {
        openQuickModal({
          title: '重命名会话标签',
          initialValue: sess.title || 'New Chat',
          onConfirm: (newTitle) => {
            if (isCur && state.activeConv) state.activeConv.title = newTitle;
            renderObsBottomTabStrip();
            host({ type: 'update_conversation_meta', conversationId: sess.id, title: newTitle });
          }
        });
      }
    });

    addCtxMenuItem(menu, icon('hash', 14), 'Show number', showNums ? icon('check', 13) : '', {
      onClick: () => {
        if (!state.settings) return;
        state.settings.showTabNumbers = !state.settings.showTabNumbers;
        host({ type: 'save_settings', settings: state.settings });
        renderObsBottomTabStrip();
      }
    });

    addCtxMenuSep(menu);
    addCtxMenuItem(menu, icon('folderPlus', 14), 'New group', '', {
      onClick: () => promptCreateNewSessionGroup(sess.id)
    });

    partGroups.forEach(g => {
      if (g.id === sess.groupId) return;
      const dotHtml = `<span style="width:9px;height:9px;border-radius:50%;background:${escapeHtml(g.color || '#22c55e')};display:inline-block;"></span>`;
      addCtxMenuItem(menu, dotHtml, `移入「${g.name}」`, '', {
        onClick: () => {
          if (isCur && state.activeConv) state.activeConv.groupId = g.id;
          host({ type: 'update_conversation_meta', conversationId: sess.id, groupId: g.id });
        }
      });
    });

    addCtxMenuItem(menu, icon('folderMinus', 14), 'Remove from group', '', {
      disabled: !inGroup,
      onClick: () => {
        if (isCur && state.activeConv) state.activeConv.groupId = '';
        host({ type: 'update_conversation_meta', conversationId: sess.id, groupId: '' });
      }
    });

    addCtxMenuSep(menu);
    addCtxMenuItem(menu, icon('close', 14), 'Close tab', '', {
      danger: true,
      disabled: state.busy && isCur,
      onClick: () => { host({ type: 'close_conversation_tab', conversationId: sess.id }); }
    });

    positionContextMenuAt(menu, tabEl, ev.clientX, ev.clientY);
  }

  function openGroupPillContextMenu(ev, pillEl, grp) {
    ev.preventDefault();
    ev.stopPropagation();
    closeAllComposerPopovers();

    const menu = el('tabContextMenu');
    menu.innerHTML = '';

    const swRow = document.createElement('div');
    swRow.className = 'tab-ctx-swatches';
    GROUP_COLORS.forEach(col => {
      const sw = document.createElement('button');
      sw.type = 'button';
      sw.className = 'color-swatch' + (col.toLowerCase() === String(grp.color || '').toLowerCase() ? ' selected' : '');
      sw.style.background = col;
      sw.setAttribute('aria-label', `设置组颜色 ${col}`);
      sw.addEventListener('click', (e2) => {
        e2.stopPropagation();
        closeTabContextMenu();
        host({ type: 'upsert_session_group', id: grp.id, color: col });
      });
      swRow.appendChild(sw);
    });
    menu.appendChild(swRow);
    addCtxMenuSep(menu);

    addCtxMenuItem(menu, icon('edit', 14), '重命名会话组…', '', {
      onClick: () => {
        openQuickModal({
          title: '编辑会话组',
          initialValue: grp.name || 'Group',
          showColorPicker: true,
          initialColor: grp.color || GROUP_COLORS[0],
          onConfirm: (newName, newCol) => {
            host({ type: 'upsert_session_group', id: grp.id, name: newName, color: newCol });
          }
        });
      }
    });

    addCtxMenuItem(menu, icon('plus', 14), '在组内新建会话', '', {
      disabled: state.busy,
      onClick: () => {
        const curScope = getActiveSwDocScope();
        startNewConversationForScope(curScope.title === '全局未绑定文档' ? '' : curScope.title, curScope.path, grp.id);
      }
    });

    addCtxMenuSep(menu);
    addCtxMenuItem(menu, icon('folderMinus', 14), '解散会话组 (保留标签)', '', {
      onClick: () => {
        if (state.activeConv && state.activeConv.groupId === grp.id) state.activeConv.groupId = '';
        host({ type: 'ungroup_session_group', groupId: grp.id, closeTabs: false });
      }
    });

    addCtxMenuItem(menu, icon('close', 14), '关闭整组标签', '', {
      danger: true,
      disabled: state.busy,
      onClick: () => { host({ type: 'ungroup_session_group', groupId: grp.id, closeTabs: true }); }
    });

    positionContextMenuAt(menu, pillEl, ev.clientX, ev.clientY);
  }

  function renderObsBottomTabStrip() {
    const strip = el('obsTabStrip');
    if (!strip) return;

    if (!strip._wheelBound) {
      strip._wheelBound = true;
      strip.addEventListener('wheel', (ev) => {
        if (ev.deltaY !== 0) { ev.preventDefault(); strip.scrollLeft += ev.deltaY; }
      }, { passive: false });
    }

    const convs = (state.memoryState && state.memoryState.conversations) || [];
    const curScope = getActiveSwDocScope();
    const curId = (state.activeConv && state.activeConv.id) || '';
    const curTitle = (state.activeConv && state.activeConv.title) || 'New Chat';
    const showNums = !!(state.settings && state.settings.showTabNumbers);

    const openPartTabs = convs.filter(c => {
      if (c.id === curId) return true;
      if (c.tabOpen === false) return false;
      const cKey = getDocScopeKey(c.documentPath, c.documentTitle);
      return curScope.key === '__global__' ? true : (cKey === curScope.key);
    }).slice().sort((a, b) => String(a.createdAt || '').localeCompare(String(b.createdAt || '')));

    if (curId && !openPartTabs.some(c => c.id === curId)) {
      openPartTabs.push({
        id: curId,
        title: curTitle,
        groupId: (state.activeConv && state.activeConv.groupId) || '',
        tabOpen: true
      });
    }

    const partGroups = getPartSessionGroups(curScope, openPartTabs);
    const validGroupIds = new Set(partGroups.map(g => g.id));

    strip.innerHTML = '';
    let activeTabNode = null;
    let tabCounter = 0;

    function createSessionTabElement(sess, groupObj) {
      tabCounter++;
      const isCur = sess.id === curId;
      const rawLabel = (isCur ? curTitle : (sess.title || 'New Chat'));
      const displayLabel = showNums ? `${tabCounter} · ${rawLabel}` : rawLabel;

      const tabBtn = document.createElement('button');
      tabBtn.type = 'button';
      tabBtn.setAttribute('role', 'tab');
      tabBtn.setAttribute('aria-selected', isCur ? 'true' : 'false');
      tabBtn.className = 'obs-tab' + (isCur ? ' active' : '') + (groupObj ? ' in-group' : '');
      if (groupObj) tabBtn.style.setProperty('--grp-color', groupObj.color || '#22c55e');
      if (isCur) tabBtn.id = 'curConvTitle';
      tabBtn.title = `${rawLabel}${groupObj ? ' [' + groupObj.name + ']' : ''}（右键打开标签菜单）`;
      tabBtn.textContent = displayLabel;

      tabBtn.addEventListener('click', () => {
        if (!isCur && !state.busy) host({ type: 'load_conversation', conversationId: sess.id });
      });
      tabBtn.addEventListener('dblclick', () => {
        openQuickModal({
          title: '重命名会话标签',
          initialValue: rawLabel,
          onConfirm: (newTitle) => {
            if (isCur && state.activeConv) state.activeConv.title = newTitle;
            renderObsBottomTabStrip();
            host({ type: 'update_conversation_meta', conversationId: sess.id, title: newTitle });
          }
        });
      });
      tabBtn.addEventListener('auxclick', (ev) => {
        if (ev.button === 1 && !(state.busy && isCur)) {
          ev.preventDefault();
          host({ type: 'close_conversation_tab', conversationId: sess.id });
        }
      });
      tabBtn.addEventListener('contextmenu', (ev) => {
        openSessionTabContextMenu(ev, tabBtn, sess, partGroups);
      });

      if (isCur) activeTabNode = tabBtn;
      strip.appendChild(tabBtn);
    }

    partGroups.forEach(grp => {
      const members = openPartTabs.filter(t => t.groupId === grp.id);
      const pill = document.createElement('button');
      pill.type = 'button';
      const col = grp.color || '#22c55e';
      pill.className = 'obs-group-pill' + (grp.collapsed ? ' collapsed' : '');
      pill.style.borderColor = col;
      pill.style.background = hexToRgba(col, 0.17);
      pill.textContent = (grp.collapsed && members.length > 0) ? `${grp.name} (${members.length})` : (grp.name || 'Group');
      pill.title = `会话组：${grp.name}（左键折叠/展开，右键管理会话组）`;

      pill.addEventListener('click', () => {
        grp.collapsed = !grp.collapsed;
        renderObsBottomTabStrip();
        host({ type: 'upsert_session_group', id: grp.id, collapsed: grp.collapsed });
      });
      pill.addEventListener('contextmenu', (ev) => { openGroupPillContextMenu(ev, pill, grp); });
      strip.appendChild(pill);

      if (!grp.collapsed) members.forEach(m => createSessionTabElement(m, grp));
    });

    openPartTabs.filter(t => !t.groupId || !validGroupIds.has(t.groupId)).forEach(sess => {
      createSessionTabElement(sess, null);
    });

    if (activeTabNode) {
      requestAnimationFrame(() => {
        try { activeTabNode.scrollIntoView({ behavior: 'smooth', inline: 'nearest', block: 'nearest' }); } catch (_) {}
      });
    }
  }

  function refreshSessionTabsAndUsage() {
    const convs = (state.memoryState && state.memoryState.conversations) || [];
    if (state.activeConv && state.activeConv.id) {
      const meta = convs.find(c => c.id === state.activeConv.id);
      if (meta) {
        if (meta.title) state.activeConv.title = meta.title;
        state.activeConv.groupId = meta.groupId || '';
      }
    }
    renderObsBottomTabStrip();
    updateContextUsageGauge();
    if (el('obsHistoryPopover').classList.contains('open')) renderObsHistoryPopover();
  }

  function renderProfiles() {
    if (!state.settings || !Array.isArray(state.settings.profiles)) return;
    [el('profileSelect'), el('cfgProfileSelect')].forEach(sel => {
      sel.innerHTML = '';
      state.settings.profiles.forEach(p => {
        const opt = document.createElement('option');
        opt.value = p.id;
        opt.textContent = p.name;
        if (p.id === state.settings.activeProfileId) opt.selected = true;
        sel.appendChild(opt);
      });
    });
    el('chkAutoSync').checked = !!state.settings.autoSyncSelection;
    updateShieldAndModelToolbarUi();
  }

  function renderSelectionChips() {
    const sel = state.selection || { selections: [] };
    const items = Array.isArray(sel.selections) ? sel.selections : [];
    el('docInfo').textContent = sel.documentTitle
      ? `当前文档：${sel.documentTitle} (${sel.documentType}${sel.activeConfiguration ? ' · ' + sel.activeConfiguration : ''})`
      : '当前文档：未打开模型';
    el('attachSummary').textContent = `附带当前选中特征 (${items.length} 项)`;
    const plusDot = el('plusAttachDot');
    if (plusDot) plusDot.classList.toggle('on', items.length > 0 && el('chkAttachSelection').checked);
    renderObsBottomTabStrip();
    updateContextUsageGauge();

    const list = el('chipList');
    list.innerHTML = '';
    if (items.length === 0) {
      list.innerHTML = '<span class="empty-context">在特征树或图形区选中特征/面/边/组件，即可作为上下文提交给 CLI Agent</span>';
      el('inspectorBox').classList.remove('open');
      state.inspectedIndex = -1;
      return;
    }

    items.forEach((item, idx) => {
      const chip = document.createElement('div');
      chip.className = 'chip';
      const summary = geometryLabel(item);
      const dimBadge = summary ? ' · ' + summary : '';
      chip.innerHTML =
        `<span class="chip-kind">${escapeHtml(item.kind || 'Item')}</span>` +
        `<span class="chip-name">${escapeHtml(item.name || ('#' + (idx + 1)))}${escapeHtml(dimBadge)}</span>` +
        `<button class="chip-mention" aria-label="引用第 ${idx + 1} 项" title="引用到输入框">@</button>` +
        `<span class="chip-remove" data-rm="${idx}" title="移除此项">${icon('close', 11)}</span>`;
      chip.querySelector('.chip-mention').onclick = ev => {
        ev.stopPropagation();
        chooseCompletion({ items: [selectionItem(item, idx)] });
      };

      chip.addEventListener('click', (ev) => {
        const rmTarget = ev.target && ev.target.closest ? ev.target.closest('[data-rm]') : null;
        if (rmTarget) {
          ev.stopPropagation();
          items.splice(Number(rmTarget.getAttribute('data-rm')), 1);
          renderSelectionChips();
          return;
        }
        state.inspectedIndex = idx;
        el('inspectorTitle').textContent = `${item.kind}: ${item.name}`;
        const inspectPayload = (sel.measurement && Object.keys(sel.measurement).length > 0)
          ? { item, nativeMeasure: sel.measurement }
          : item;
        el('inspectorJson').textContent = JSON.stringify(inspectPayload, null, 2);
        el('btnReselectInSw').style.display = item.persistRef ? 'inline-flex' : 'none';
        el('inspectorBox').classList.add('open');
      });
      list.appendChild(chip);
    });
  }

  function appendSystemMessage(text, isError) {
    const div = document.createElement('div');
    div.className = 'msg ' + (isError ? 'error' : 'system');
    div.textContent = text;
    el('chatStream').appendChild(div);
    scrollToBottom(false);
  }

  function registerTurnTick(userMsgEl, promptText) {
    const idx = state.turns.length;
    const preview = compactOneLine(promptText, 44) || `第 ${idx + 1} 轮对话`;
    userMsgEl.setAttribute('data-turn-idx', String(idx));
    state.turns.push({ index: idx, el: userMsgEl, preview });

    const rail = el('turnRail');
    const tooltip = el('turnTooltip');
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'turn-tick';
    btn.setAttribute('data-turn', String(idx));
    btn.setAttribute('aria-label', `跳转到第 ${idx + 1} 轮对话`);
    btn.innerHTML = '<span class="tick-bar"></span>';

    btn.addEventListener('mouseenter', () => {
      const rect = btn.getBoundingClientRect();
      tooltip.textContent = `#${idx + 1} ${preview}`;
      tooltip.style.top = `${Math.max(8, Math.round(rect.top + rect.height / 2 - 13))}px`;
      tooltip.style.display = 'block';
    });
    btn.addEventListener('mouseleave', () => { tooltip.style.display = 'none'; });
    btn.addEventListener('click', () => {
      tooltip.style.display = 'none';
      setActiveTurnTick(idx);
      userMsgEl.scrollIntoView({ behavior: 'smooth', block: 'start' });
      userMsgEl.classList.remove('turn-flash');
      void userMsgEl.offsetWidth;
      userMsgEl.classList.add('turn-flash');
    });

    rail.appendChild(btn);
    rail.classList.add('visible');
    setActiveTurnTick(idx);
  }

  function setActiveTurnTick(activeIdx) {
    if (state.activeTurnIndex === activeIdx) return;
    state.activeTurnIndex = activeIdx;
    const rail = el('turnRail');
    Array.from(rail.children).forEach((child, i) => {
      child.classList.toggle('active', i === activeIdx);
    });
  }

  let scrollRafPending = false;
  el('chatStream').addEventListener('scroll', () => {
    const stream = el('chatStream');
    state.autoScrollEnabled = isNearBottom(stream);
    updateScrollBottomButton();

    if (scrollRafPending || state.turns.length === 0) return;
    scrollRafPending = true;
    requestAnimationFrame(() => {
      scrollRafPending = false;
      const threshold = stream.scrollTop + stream.clientHeight * 0.35;
      let current = 0;
      for (let i = 0; i < state.turns.length; i++) {
        if (state.turns[i].el.offsetTop <= threshold) current = i;
        else break;
      }
      if (isNearBottom(stream)) current = state.turns.length - 1;
      setActiveTurnTick(current);
    });
  }, { passive: true });

  el('btnScrollBottom').addEventListener('click', () => {
    scrollToBottom(true);
  });

  function appendUserMessage(text, attachedItems, skipRecord, attachedWebLinks, images = []) {
    resetStreamingTurnPointers();
    removeWelcomeCardIfPresent();
    const div = document.createElement('div');
    div.className = 'msg user';
    let badgesHtml = '';
    const cleanBadges = [];
    const cleanWebLinks = [];
    if (attachedItems && attachedItems.length > 0) {
      attachedItems.forEach(i => cleanBadges.push({ kind: i.kind || 'Item', name: i.name || '' }));
    }
    if (attachedWebLinks && attachedWebLinks.length > 0) {
      attachedWebLinks.forEach(w => {
        if (w && w.url) {
          cleanWebLinks.push({
            url: String(w.url),
            shortName: String(w.shortName || w.title || w.url),
            title: String(w.title || w.shortName || '')
          });
        }
      });
    }
    if (cleanBadges.length > 0 || cleanWebLinks.length > 0) {
      const itemHtml = cleanBadges.map(i => `<span class="msg-badge">${i.kind === 'Skill' ? '/' : '@' + escapeHtml(kindLabels[i.kind] || i.kind) + ': '}${escapeHtml(i.name)}</span>`).join('');
      const webHtml = cleanWebLinks.map(w => {
        const tip = w.title && w.title !== w.shortName ? `${w.title}\n${w.url}` : w.url;
        return `<button type="button" class="msg-web-pill" data-url="${escapeHtml(w.url)}" title="${escapeHtml(tip)}">${icon('globe', 11)}<span>${escapeHtml(w.shortName)}</span></button>`;
      }).join('');
      badgesHtml = '<div class="msg-badges">' + itemHtml + webHtml + '</div>';
    }
    div.innerHTML = badgesHtml + `<div class="md-content">${renderRichContent(text)}${buildImageGridHtml(images)}</div>`;
    div.querySelectorAll('.msg-web-pill').forEach(btn => {
      btn.addEventListener('click', () => {
        const targetUrl = btn.getAttribute('data-url');
        if (targetUrl && /^https?:\/\//i.test(targetUrl)) host({ type: 'open_url', url: targetUrl });
      });
    });
    el('chatStream').appendChild(div);
    hydrateChatImages(div);
    registerTurnTick(div, text || (cleanWebLinks[0] ? cleanWebLinks[0].shortName : ''));

    if (!skipRecord && state.activeConv) {
      if (!Array.isArray(state.activeConv.entries)) state.activeConv.entries = [];
      state.activeConv.entries.push({ kind: 'user', text, badges: cleanBadges, webLinks: cleanWebLinks, images, ts: new Date().toISOString() });
      if (!state.activeConv.title || state.activeConv.title === '新会话' || state.activeConv.title === 'New Chat') {
        state.activeConv.title = compactOneLine(text || (cleanWebLinks[0] ? cleanWebLinks[0].shortName : ''), 32) || 'New Chat';
        renderObsBottomTabStrip();
      }
      scheduleSaveConversation(true);
    }
    scrollToBottom(true);
  }

  function renderWelcomeCardHtml() {
    const autoConn = (!state.settings || state.settings.autoConnectLastCli !== false) ? '已开启默认自动连接上次 CLI' : '手动连接模式';
    return `<div class="welcome-card">` +
      `<h3>SolidWorks ACP 侧栏宿主就绪</h3>` +
      `<ul>` +
        `<li><b>单零件会话组编排</b>：当前${escapeHtml(autoConn)}。点击底部新建会话组按钮或<b>右键会话标签</b>可将同一零件的多个会话编排为会话组；长期记忆交由底层 CLI Agent Harness 原生承担。</li>` +
        `<li><b>实时模型特征上下文</b>：在 SolidWorks 中点选任意特征、面、边或装配组件，自动提取尺寸与拓扑并附带提交；点击回复中蓝色特征名可一键回模定位。</li>` +
      `</ul>` +
    `</div>`;
  }

  function planStatusIconHtml(status) {
    if (status === 'completed') return `<span class="plan-icon done">${icon('checkCircle', 13)}</span>`;
    if (status === 'in_progress') return `<span class="plan-icon active">${icon('clock', 13)}</span>`;
    return `<span class="plan-icon todo">${icon('circle', 13)}</span>`;
  }

  function hydrateConversation(convObj) {
    if (state.saveTimer !== null) scheduleSaveConversation(true);
    resetStreamingTurnPointers();
    state.turns = [];
    state.activeTurnIndex = -1;
    state.toolCards = {};
    state.autoScrollEnabled = true;

    const stream = el('chatStream');
    const rail = el('turnRail');
    stream.innerHTML = '';
    rail.innerHTML = '';
    rail.classList.remove('visible');
    el('turnTooltip').style.display = 'none';

    state.activeConv = convObj || { id: '', title: 'New Chat', groupId: '', entries: [] };
    if (!Array.isArray(state.activeConv.entries)) state.activeConv.entries = [];

    refreshSessionTabsAndUsage();
    renderPromptQueueBar();
    updateComposerActionButtons();

    const entries = state.activeConv.entries;
    if (entries.length === 0) {
      stream.innerHTML = renderWelcomeCardHtml();
      updateScrollBottomButton();
      return;
    }

    entries.forEach((entry, eIdx) => {
      if (!entry || !entry.kind) return;
      if (entry.kind === 'user') {
        appendUserMessage(entry.text || '', entry.badges || [], true, entry.webLinks || [], entry.images || []);
      } else if (entry.kind === 'process') {
        const pg = ensureActiveProcessGroup(entry);
        if (entry.hasThought && entry.thoughtText) {
          pg.hasThought = true;
          const det = document.createElement('details');
          det.className = 'thought-card';
          det.innerHTML = `<summary><span class="tc-title">${icon('brain', 12)}<span>思考推理过程</span></span><span style="font-size:10.5px;">详情</span></summary><div class="thought-body"></div>`;
          det.querySelector('.thought-body').textContent = entry.thoughtText;
          pg.itemsEl.appendChild(det);
        }
        if (Array.isArray(entry.tools)) {
          entry.tools.forEach((t, tIdx) => {
            const tid = `hist_${eIdx}_${tIdx}`;
            const det = document.createElement('details');
            det.className = 'tool-card';
            const st = t.status || 'completed';
            const singleTitle = compactOneLine(t.title || 'Tool Call', 120);
            det.innerHTML =
              `<summary><span class="tc-title">${icon('wrench', 12)}<span>${escapeHtml(singleTitle)}</span></span><span class="badge-status st-${escapeHtml(st)} tc-status">${escapeHtml(st)}</span></summary>` +
              `<div class="tool-body tc-body"></div>`;
            det.querySelector('.tc-title').title = t.title || '';
            det.querySelector('.tc-body').textContent = t.body || '已完成';
            pg.itemsEl.appendChild(det);
            pg.toolIds.push(tid);
            pg.latestTitle = singleTitle;
            state.toolCards[tid] = { root: det, group: pg, title: t.title, status: st };
          });
        }
        updateProcessGroupHeader(pg, true);
      } else if (entry.kind === 'assistant') {
        const div = document.createElement('div');
        div.className = 'msg assistant';
        div.innerHTML = '<div class="md-content"></div>';
        renderAssistant(div.firstChild, entry, false);
        stream.appendChild(div);
      } else if (entry.kind === 'choice') {
        choices.mount(stream, entry.model, answerChoice);
      } else if (entry.kind === 'plan' && Array.isArray(entry.entries)) {
        const div = document.createElement('div');
        div.className = 'plan-card';
        div.innerHTML = '<div class="plan-title">执行计划</div>' +
          entry.entries.map(e => `<div class="plan-item">${planStatusIconHtml(e.status)}<span>${escapeHtml(e.content || e.title || '')}</span></div>`).join('');
        stream.appendChild(div);
      } else if (entry.kind === 'system') {
        const div = document.createElement('div');
        div.className = 'msg ' + (entry.isError ? 'error' : 'system');
        div.textContent = entry.text || '';
        stream.appendChild(div);
      }
    });

    hydrateChatImages(stream);
    scrollToBottom(true);
  }

  function extractBlockText(contentBlock) {
    if (!contentBlock) return '';
    if (typeof contentBlock === 'string') return contentBlock;
    if (contentBlock.type === 'text') return contentBlock.text || '';
    if (contentBlock.type === 'image') {
      const img = extractNativeImageItem(contentBlock);
      if (img && img.kind === 'local') {
        return `\n![${img.name}](${img.src})\n`;
      }
      if (img && img.kind === 'direct') {
        return '';
      }
      return '';
    }
    if (contentBlock.type === 'resource' && contentBlock.resource) {
      return contentBlock.resource.text || `[Resource: ${contentBlock.resource.uri || ''}]`;
    }
    if (contentBlock.type === 'resource_link') {
      return `[Link: ${contentBlock.name || contentBlock.uri || ''}]`;
    }
    return JSON.stringify(contentBlock);
  }

  function handleSessionUpdate(params) {
    if (!params || !params.update) return;
    const u = params.update;
    const kind = u.sessionUpdate;
    if (kind === 'available_commands_update') {
      commands = (u.availableCommands || []).filter(c => c && typeof c.name === 'string')
        .map(c => ({ ...c, kind: 'command', sessionId: params.sessionId }));
      if (completion?.menu.id === 'slashPopover') showCompletion();
      return;
    }

    if (kind === 'agent_message_chunk') {
      const nativeImg = u.content && u.content.type === 'image' ? extractNativeImageItem(u.content) : null;
      const chunk = extractBlockText(u.content);
      if (!state.activeAssistantEl) {
        finalizeActiveProcessGroup();
        removeWelcomeCardIfPresent();
        const div = document.createElement('div');
        div.className = 'msg assistant';
        div.innerHTML = '<div class="md-content"></div>';
        el('chatStream').appendChild(div);
        state.activeAssistantEl = div.querySelector('.md-content');
        state.activeAssistantText = '';
        state.activeAssistantEntry = { kind: 'assistant', text: '', ts: new Date().toISOString() };
        if (state.activeConv && Array.isArray(state.activeConv.entries)) {
          state.activeConv.entries.push(state.activeAssistantEntry);
        }
      }
      if (nativeImg && nativeImg.kind === 'direct') {
        // Render inline data/http ACP image directly without dumping large base64 into SessionMemoryStore
        const wrap = document.createElement('div');
        wrap.className = 'chat-img-grid';
        wrap.setAttribute('data-count', '1');
        wrap.innerHTML = buildImageCardHtml(nativeImg);
        state.activeAssistantEl.parentNode.appendChild(wrap);
        hydrateChatImages(wrap);
        scrollToBottom(false);
      } else {
        state.activeAssistantText += chunk;
        if (state.activeAssistantEntry) state.activeAssistantEntry.text = state.activeAssistantText;
        scheduleAssistantRender();
        scheduleSaveConversation(false);
      }
    } else if (kind === 'agent_thought_chunk') {
      const chunk = extractBlockText(u.content);
      const pg = ensureActiveProcessGroup();
      pg.hasThought = true;
      pg.entryObj.hasThought = true;
      if (!state.activeThoughtEl) {
        const det = document.createElement('details');
        det.className = 'thought-card';
        det.innerHTML = `<summary><span class="tc-title">${icon('brain', 12)}<span>思考推理过程</span></span><span style="font-size:10.5px;">详情</span></summary><div class="thought-body"></div>`;
        pg.itemsEl.appendChild(det);
        state.activeThoughtEl = det.querySelector('.thought-body');
        state.activeThoughtText = '';
      }
      state.activeThoughtText += chunk;
      pg.entryObj.thoughtText = state.activeThoughtText.slice(0, 6000);
      state.activeThoughtEl.textContent = state.activeThoughtText;
      updateProcessGroupHeader(pg, false);
      scheduleSaveConversation(false);
      scrollToBottom(false);
    } else if (kind === 'tool_call' || kind === 'tool_call_update') {
      if (state.assistantRenderRaf !== null) {
        cancelAnimationFrame(state.assistantRenderRaf);
        flushAssistantRender();
      }
      state.activeAssistantEl = null;
      state.activeAssistantText = '';
      state.activeAssistantEntry = null;

      const id = u.toolCallId || ('tc_' + Date.now());
      let cardObj = state.toolCards[id];
      const pg = cardObj && cardObj.group ? cardObj.group : ensureActiveProcessGroup();

      if (!cardObj) {
        const det = document.createElement('details');
        det.className = 'tool-card';
        det.innerHTML =
          `<summary><span class="tc-title">${icon('wrench', 12)}<span class="tc-title-text"></span></span><span class="badge-status st-pending tc-status">pending</span></summary>` +
          `<div class="tool-body tc-body"></div>`;
        pg.itemsEl.appendChild(det);
        pg.toolIds.push(id);
        const persistedTool = { id, title: u.title || u.name || 'Tool Call', status: u.status || 'pending', body: '' };
        pg.entryObj.tools.push(persistedTool);
        cardObj = {
          root: det,
          group: pg,
          persistedTool,
          title: persistedTool.title,
          status: persistedTool.status,
          rawInput: u.rawInput,
          rawOutput: u.rawOutput,
          content: u.content
        };
        state.toolCards[id] = cardObj;
      } else {
        if (u.title) cardObj.title = u.title;
        if (u.status) cardObj.status = u.status;
        if (u.rawInput !== undefined) cardObj.rawInput = u.rawInput;
        if (u.rawOutput !== undefined) cardObj.rawOutput = u.rawOutput;
        if (u.content !== undefined) cardObj.content = u.content;
      }

      const question = !cardObj.choice && choices.parse(u.rawInput);
      if (question) {
        turnHasChoices = true;
        cardObj.choice = question;
        state.activeConv.entries.push({ kind: 'choice', model: question });
        choices.mount(el('chatStream'), question, answerChoice);
      }
      const singleLineTitle = compactOneLine(cardObj.title, 120);
      const titleWrap = cardObj.root.querySelector('.tc-title');
      const titleTxt = cardObj.root.querySelector('.tc-title-text');
      if (titleTxt) titleTxt.textContent = singleLineTitle;
      else titleWrap.innerHTML = `${icon('wrench', 12)}<span>${escapeHtml(singleLineTitle)}</span>`;
      titleWrap.title = cardObj.title || '';

      pg.latestTitle = singleLineTitle;

      const stEl = cardObj.root.querySelector('.tc-status');
      stEl.textContent = cardObj.status || 'running';
      stEl.className = 'badge-status tc-status st-' + (cardObj.status || 'pending');

      const bodyParts = [];
      const toolImages = [];
      if (cardObj.title && cardObj.title.length > 80) bodyParts.push('Command / Title:\n' + cardObj.title);
      if (cardObj.rawInput !== undefined && cardObj.rawInput !== null) {
        bodyParts.push('Input:\n' + (typeof cardObj.rawInput === 'string' ? cardObj.rawInput : JSON.stringify(cardObj.rawInput, null, 2)));
      }
      if (Array.isArray(cardObj.content) && cardObj.content.length > 0) {
        const rendered = cardObj.content.map(c => {
          if (c.type === 'diff') return `Diff (${c.path}):\n${c.newText || ''}`;
          if (c.type === 'image') {
            const imgItem = extractNativeImageItem(c);
            if (imgItem) {
              toolImages.push(imgItem);
              return `[图片: ${imgItem.name}]`;
            }
          }
          if (c.type === 'content') {
            if (c.content && c.content.type === 'image') {
              const imgItem = extractNativeImageItem(c.content);
              if (imgItem) {
                toolImages.push(imgItem);
                return `[图片: ${imgItem.name}]`;
              }
            }
            return extractBlockText(c.content);
          }
          return JSON.stringify(c);
        }).join('\n');
        bodyParts.push('Output:\n' + rendered);
      } else if (cardObj.rawOutput !== undefined && cardObj.rawOutput !== null) {
        bodyParts.push('Output:\n' + (typeof cardObj.rawOutput === 'string' ? cardObj.rawOutput : JSON.stringify(cardObj.rawOutput, null, 2)));
      }
      const fullBody = bodyParts.join('\n\n') || '执行中...';
      const bodyEl = cardObj.root.querySelector('.tc-body');
      bodyEl.textContent = fullBody;
      if (toolImages.length > 0) {
        const imgWrap = document.createElement('div');
        imgWrap.className = 'tool-body-images';
        const grid = document.createElement('div');
        grid.className = 'chat-img-grid';
        grid.setAttribute('data-count', toolImages.length === 1 ? '1' : 'multi');
        grid.innerHTML = toolImages.map(buildImageCardHtml).join('');
        imgWrap.appendChild(grid);
        bodyEl.appendChild(imgWrap);
        hydrateChatImages(imgWrap);
      }
      if (cardObj.persistedTool) {
        cardObj.persistedTool.title = cardObj.title;
        cardObj.persistedTool.status = cardObj.status;
        cardObj.persistedTool.body = fullBody.slice(0, 6000);
      }
      updateProcessGroupHeader(pg, false);
      scheduleSaveConversation(false);
      scrollToBottom(false);
    } else if (kind === 'plan' || kind === 'plan_update') {
      const entries = u.entries || [];
      if (!state.planCardEl) {
        removeWelcomeCardIfPresent();
        const div = document.createElement('div');
        div.className = 'plan-card';
        el('chatStream').appendChild(div);
        state.planCardEl = div;
        state.activePlanEntry = { kind: 'plan', entries: [] };
        if (state.activeConv && Array.isArray(state.activeConv.entries)) {
          state.activeConv.entries.push(state.activePlanEntry);
        }
      }
      if (state.activePlanEntry) state.activePlanEntry.entries = entries;
      state.planCardEl.innerHTML = '<div class="plan-title">执行计划</div>' +
        entries.map(e => `<div class="plan-item">${planStatusIconHtml(e.status)}<span>${escapeHtml(e.content || e.title || '')}</span></div>`).join('');
      scheduleSaveConversation(false);
      scrollToBottom(false);
    } else if (kind === 'current_mode_update' && u.currentModeId) {
      if (!state.sessionModes) state.sessionModes = {};
      state.sessionModes.currentModeId = u.currentModeId;
      const modeOpt = findConfigOpt('mode');
      if (modeOpt) modeOpt.currentValue = u.currentModeId;
      updateShieldAndModelToolbarUi();
      if (el('permPopover').classList.contains('open')) renderPermPopover();
    } else if (kind === 'config_option_update' && Array.isArray(u.configOptions)) {
      state.configOptions = u.configOptions;
      updateShieldAndModelToolbarUi();
      if (el('modelPopover').classList.contains('open')) renderModelPopover();
      if (el('permPopover').classList.contains('open')) renderPermPopover();
    } else if (kind === 'usage_update') {
      ingestNativeUsagePayload(u);
    }
  }

  function renderPermissionRequest(requestKey, params) {
    const tc = (params && params.toolCall) || {};
    const options = (params && params.options) || [];
    const card = document.createElement('div');
    card.className = 'perm-card';
    const detailStr = tc.rawInput
      ? (typeof tc.rawInput === 'string' ? tc.rawInput : JSON.stringify(tc.rawInput, null, 2))
      : (tc.title || '请求执行工具操作');

    card.innerHTML =
      `<div class="perm-title">${icon('alertTriangle', 14)}<span>权限审批请求：${escapeHtml(tc.title || tc.name || '敏感操作')}</span></div>` +
      `<div class="perm-detail">${escapeHtml(detailStr)}</div>` +
      `<div class="perm-actions"></div>`;

    const actions = card.querySelector('.perm-actions');
    options.forEach(opt => {
      const b = document.createElement('button');
      b.type = 'button';
      b.textContent = opt.name || opt.optionId;
      if (opt.kind === 'allow_once' || opt.kind === 'allow_always') b.className = 'primary';
      b.addEventListener('click', () => {
        host({ type: 'resolve_permission', requestKey, optionId: opt.optionId, cancelled: false });
        card.innerHTML = `<div style="font-size:11.5px;color:var(--text-secondary);">已处理权限请求：<b>${escapeHtml(opt.name || opt.optionId)}</b></div>`;
      });
      actions.appendChild(b);
    });

    const cancelBtn = document.createElement('button');
    cancelBtn.type = 'button';
    cancelBtn.className = 'danger';
    cancelBtn.textContent = '拒绝/取消';
    cancelBtn.addEventListener('click', () => {
      host({ type: 'resolve_permission', requestKey, optionId: '', cancelled: true });
      card.innerHTML = `<div style="font-size:11.5px;color:var(--danger);">已拒绝该操作请求</div>`;
    });
    actions.appendChild(cancelBtn);

    el('chatStream').appendChild(card);
    scrollToBottom(false);
  }

  function appendLog(category, text) {
    const list = el('logList');
    const row = document.createElement('div');
    row.className = 'log-entry';
    const ts = new Date().toLocaleTimeString();
    row.innerHTML = `<span class="log-ts">[${ts}]</span> <span class="log-cat cat-${escapeHtml(category)}">[${escapeHtml(category)}]</span>${escapeHtml(text)}`;
    list.appendChild(row);
    if (list.children.length > 250) list.removeChild(list.firstChild);
  }

  function loadProfileIntoForm(profileId) {
    if (!state.settings) return;
    const p = state.settings.profiles.find(x => x.id === profileId) || state.settings.profiles[0];
    if (!p) return;
    el('cfgProfileSelect').value = p.id;
    el('cfgName').value = p.name || '';
    el('cfgCommand').value = p.command || '';
    el('cfgArgs').value = p.args || '';
    const envLines = [];
    if (p.env) Object.keys(p.env).forEach(k => envLines.push(`${k}=${p.env[k]}`));
    el('cfgEnv').value = envLines.join('\n');
  }

  function openSettings() {
    if (!state.settings) return;
    renderProfiles();
    loadProfileIntoForm(state.settings.activeProfileId);
    el('cfgCwd').value = state.settings.workingDirectory || '';
    el('cfgMcpJson').value = state.settings.mcpServersJson || '{\n  "mcpServers": {}\n}';
    el('cfgAllowFs').checked = !!state.settings.allowClientFsAccess;
    el('cfgAutoApprove').checked = state.settings.autoApprovePermissions !== false;
    el('cfgAutoConnect').checked = state.settings.autoConnectLastCli !== false;
    el('cfgAutoSwitchByPart').checked = state.settings.autoSwitchSessionByPart !== false;
    el('cfgThemeMode').value = state.settings.themeMode || 'dark';
    const busySel = el('cfgBusySendMode');
    if (busySel) busySel.value = normalizeBusySendMode(state.busySendMode);
    el('settingsDrawer').classList.add('open');
  }

  function formatObsSessionDate(iso) {
    if (!iso) return '';
    const d = new Date(iso);
    if (isNaN(d.getTime())) return '';
    return `${d.getMonth() + 1}月${d.getDate()}日`;
  }

  function startNewConversationForScope(docTitle, docPath, targetGroupId) {
    if (state.busy) return;
    scheduleSaveConversation(true);
    closeAllComposerPopovers();
    host({ type: 'new_conversation', groupId: targetGroupId || '', documentTitle: docTitle || '', documentPath: docPath || '' });
  }

  function renderObsHistoryPopover() {
    const convs = (state.memoryState && state.memoryState.conversations) || [];
    const q = (el('obsSearchInput').value || '').trim().toLowerCase();
    const activeDoc = getActiveSwDocScope();

    const partMap = new Map();
    if (activeDoc.key !== '__global__') {
      partMap.set(activeDoc.key, {
        key: activeDoc.key,
        title: activeDoc.title,
        path: activeDoc.path,
        isCurrentOpen: true,
        isSelectedSubPart: false,
        count: 0
      });
    }

    const selItems = (state.selection && Array.isArray(state.selection.selections)) ? state.selection.selections : [];
    selItems.forEach(it => {
      if (it && it.referencedPath) {
        const subName = it.referencedPath.split(/[\\/]/).pop() || it.componentName || '';
        const subKey = getDocScopeKey(it.referencedPath, subName);
        if (subKey !== '__global__' && !partMap.has(subKey)) {
          partMap.set(subKey, { key: subKey, title: subName, path: it.referencedPath, isCurrentOpen: false, isSelectedSubPart: true, count: 0 });
        }
      }
    });

    convs.forEach(c => {
      const k = getDocScopeKey(c.documentPath, c.documentTitle);
      if (!partMap.has(k)) {
        partMap.set(k, {
          key: k,
          title: c.documentTitle || (k === '__global__' ? '未绑定零件对话' : '零件会话'),
          path: c.documentPath || '',
          isCurrentOpen: false,
          isSelectedSubPart: false,
          count: 1
        });
      } else {
        partMap.get(k).count++;
      }
    });

    let effScope = state.obsPartScope;
    if (effScope === '__current__') effScope = activeDoc.key !== '__global__' ? activeDoc.key : '__all__';
    else if (effScope !== '__all__' && !partMap.has(effScope)) effScope = activeDoc.key !== '__global__' ? activeDoc.key : '__all__';

    el('btnObsScopeToggle').classList.toggle('active', effScope === '__all__');
    el('btnObsScopeToggle').title = effScope === '__all__'
      ? '当前显示：跨所有零件的全部历史会话（点击切回仅当前零件）'
      : '当前显示：仅当前所选零件归属的会话（点击查看全部零件）';

    const partsEl = el('obsPartsList');
    partsEl.innerHTML = '';

    const allChip = document.createElement('button');
    allChip.type = 'button';
    allChip.className = 'obs-part-chip' + (effScope === '__all__' ? ' active' : '');
    allChip.innerHTML = `<span>全部零件 (${convs.length})</span>`;
    allChip.addEventListener('click', () => { state.obsPartScope = '__all__'; renderObsHistoryPopover(); });
    partsEl.appendChild(allChip);

    Array.from(partMap.values()).forEach(p => {
      const chip = document.createElement('button');
      chip.type = 'button';
      chip.className = 'obs-part-chip' + (effScope === p.key ? ' active' : '');
      const prefixIcon = p.isCurrentOpen
        ? `<span style="color:var(--success);display:inline-flex;">${icon('dot', 11)}</span>`
        : (p.isSelectedSubPart ? icon('target', 11) : icon('box', 11));
      chip.title = p.path || p.title;
      chip.innerHTML = `${prefixIcon}<span class="obs-part-name">${escapeHtml(p.title)}</span><span style="opacity:0.75;">${p.count}</span>`;
      chip.addEventListener('click', () => { state.obsPartScope = p.key; renderObsHistoryPopover(); });
      partsEl.appendChild(chip);
    });

    const curPartObj = partMap.get(effScope) || (activeDoc.key !== '__global__' ? activeDoc : { title: '', path: '' });
    el('btnObsPartPlus').onclick = () => {
      startNewConversationForScope(curPartObj.title === '全局未绑定文档' || curPartObj.title === '未绑定零件对话' ? '' : curPartObj.title, curPartObj.path);
    };

    const filtered = convs.filter(c => {
      if (effScope !== '__all__' && getDocScopeKey(c.documentPath, c.documentTitle) !== effScope) return false;
      if (q) {
        const hay = `${c.title || ''} ${c.preview || ''} ${c.documentTitle || ''}`.toLowerCase();
        if (!hay.includes(q)) return false;
      }
      return true;
    });

    el('obsSessionsHdrLabel').textContent = effScope === '__all__' ? 'SESSIONS · 全部零件' : `SESSIONS · ${curPartObj.title || '当前零件'}`;
    el('obsSessionsCountLabel').textContent = `${filtered.length} 条`;

    const listEl = el('obsSessionsList');
    listEl.innerHTML = '';

    if (filtered.length === 0) {
      listEl.innerHTML =
        `<div style="color:var(--text-muted);font-size:11.5px;text-align:center;padding:22px 12px;">` +
          `该零件下暂无历史对话，点击右上角 <b>+</b> 或下方 <b>New Chat</b> 开启此零件专属会话` +
        `</div>`;
      return;
    }

    filtered.forEach(c => {
      const isCur = state.activeConv && state.activeConv.id === c.id;
      const row = document.createElement('div');
      row.className = 'obs-sess-row' + (isCur ? ' active' : '');

      const delKey = 'del_conv_' + c.id;
      const isConfirmingDel = state.pendingConfirmKey === delKey;
      const grpObj = getSessionGroupById(c.groupId);
      const grpBadge = grpObj
        ? `<span style="display:inline-block;font-size:10px;padding:0 5px;border-radius:4px;border:1px solid ${escapeHtml(grpObj.color)};color:${escapeHtml(grpObj.color)};">${escapeHtml(grpObj.name)}</span>`
        : '';
      const partSuffix = (effScope === '__all__' && c.documentTitle) ? ` · ${c.documentTitle}` : '';
      const openHint = c.tabOpen !== false ? '已打开标签' : formatObsSessionDate(c.updatedAt);
      const subText = isCur ? `当前打开${c.documentTitle ? ' · ' + c.documentTitle : ''}` : `${openHint}${partSuffix}`;

      row.innerHTML =
        `<span class="obs-sess-icon">${icon('message', 15)}</span>` +
        `<div class="obs-sess-main">` +
          `<div class="obs-sess-title">${c.pinned ? iconSpan('pin', 11) : ''}${grpBadge}<span style="overflow:hidden;text-overflow:ellipsis;">${escapeHtml(c.title || 'New Chat')}</span></div>` +
          `<div class="obs-sess-sub">${escapeHtml(subText)}</div>` +
        `</div>` +
        `<div class="obs-sess-acts">` +
          `<button type="button" class="obs-icon-btn" data-act="pin" title="置顶/取消置顶" aria-label="置顶会话" style="width:22px;height:22px;">${icon(c.pinned ? 'starFilled' : 'star', 12)}</button>` +
          `<button type="button" class="obs-icon-btn" data-act="rename" title="重命名" aria-label="重命名会话" style="width:22px;height:22px;">${icon('edit', 12)}</button>` +
          `<button type="button" class="obs-icon-btn" data-act="delete" title="删除" aria-label="删除会话" style="width:auto;padding:0 4px;height:22px;font-size:10.5px;color:${isConfirmingDel ? 'var(--danger)' : 'var(--text-secondary)'};">${isConfirmingDel ? '确认?' : icon('trash', 12)}</button>` +
        `</div>`;

      row.querySelector('[data-act="pin"]').addEventListener('click', ev => {
        ev.stopPropagation();
        host({ type: 'update_conversation_meta', conversationId: c.id, pinned: !c.pinned });
      });

      row.querySelector('[data-act="rename"]').addEventListener('click', ev => {
        ev.stopPropagation();
        openQuickModal({
          title: '重命名历史会话',
          initialValue: c.title || 'New Chat',
          onConfirm: (newTitle) => {
            if (isCur && state.activeConv) state.activeConv.title = newTitle;
            renderObsBottomTabStrip();
            host({ type: 'update_conversation_meta', conversationId: c.id, title: newTitle });
          }
        });
      });

      row.querySelector('[data-act="delete"]').addEventListener('click', ev => {
        ev.stopPropagation();
        if (state.pendingConfirmKey !== delKey) {
          state.pendingConfirmKey = delKey;
          renderObsHistoryPopover();
          setTimeout(() => {
            if (state.pendingConfirmKey === delKey) {
              state.pendingConfirmKey = '';
              if (el('obsHistoryPopover').classList.contains('open')) renderObsHistoryPopover();
            }
          }, 2600);
          return;
        }
        state.pendingConfirmKey = '';
        if (state.activeConv?.id === c.id) {
          clearTimeout(state.saveTimer);
          state.saveTimer = null;
        }
        host({ type: 'delete_conversation', conversationId: c.id });
      });

      row.addEventListener('click', () => {
        if (state.busy) return;
        closeAllComposerPopovers();
        if (!isCur) host({ type: 'load_conversation', conversationId: c.id });
      });

      listEl.appendChild(row);
    });
  }

  // Wire UI Events
  el('profileSelect').addEventListener('change', (e) => {
    if (!state.settings) return;
    resetProfileCompletions(e.target.value);
    state.settings.activeProfileId = e.target.value;
    host({ type: 'save_settings', settings: state.settings });
    if (state.connected && !state.busy) {
      state.connecting = true;
      updateConnectionUi({ autoLabel: '正在切换并连接所选 CLI...' });
      host({
        type: 'connect_agent',
        profileId: e.target.value,
        conversationId: (state.activeConv && state.activeConv.id) || '',
        preferredAcpSessionId: null,
        forceRestart: true
      });
    }
  });

  el('btnConnect').addEventListener('click', () => {
    if (state.connected) {
      host({ type: 'disconnect_agent' });
    } else {
      state.connecting = true;
      updateConnectionUi({ autoLabel: '正在启动外部 CLI 并执行 ACP 握手...' });
      host({
        type: 'connect_agent',
        profileId: el('profileSelect').value,
        conversationId: (state.activeConv && state.activeConv.id) || '',
        preferredAcpSessionId: (state.activeConv && state.activeConv.acpSessionId) || null,
        forceRestart: false
      });
    }
  });

  el('btnNewSession').addEventListener('click', () => {
    const curScope = getActiveSwDocScope();
    startNewConversationForScope(curScope.title === '全局未绑定文档' ? '' : curScope.title, curScope.path, '');
  });

  el('btnPlusMenu').addEventListener('click', (ev) => { ev.stopPropagation(); toggleComposerPopover('plusPopover'); });
  el('btnPlusCapture').addEventListener('click', () => { closeAllComposerPopovers(); host({ type: 'capture_selection' }); });
  el('chkAttachSelection').addEventListener('change', renderSelectionChips);

  el('btnPermMenu').addEventListener('click', (ev) => { ev.stopPropagation(); toggleComposerPopover('permPopover'); });
  el('btnPermAutoBypass').addEventListener('click', () => {
    if (state.settings) { state.settings.autoApprovePermissions = true; host({ type: 'save_settings', settings: state.settings }); }
    updateShieldAndModelToolbarUi();
    renderPermPopover();
    showToast('已切换为完全免审批自动放行模式');
  });
  el('btnPermManualAsk').addEventListener('click', () => {
    if (state.settings) { state.settings.autoApprovePermissions = false; host({ type: 'save_settings', settings: state.settings }); }
    updateShieldAndModelToolbarUi();
    renderPermPopover();
    showToast('已切换为按 Agent 模式审批');
  });

  el('btnModelMenu').addEventListener('click', (ev) => { ev.stopPropagation(); toggleComposerPopover('modelPopover'); });

  el('statusRingWrap').addEventListener('mouseenter', () => {
    if (el('ctxUsagePopover').classList.contains('open')) return;
    updateContextUsageGauge();
    const tip = el('ctxHoverTooltip');
    tip.textContent = state.ctxHoverText;
    tip.style.left = '6px';
    tip.style.top = '6px';
    tip.style.display = 'block';
    const r = el('statusRingWrap').getBoundingClientRect();
    const tRect = tip.getBoundingClientRect();
    const left = Math.max(6, Math.min(r.left + r.width / 2 - tRect.width / 2, window.innerWidth - tRect.width - 6));
    const top = Math.max(6, r.top - tRect.height - 7);
    tip.style.left = `${Math.round(left)}px`;
    tip.style.top = `${Math.round(top)}px`;
  });
  el('statusRingWrap').addEventListener('mouseleave', () => { el('ctxHoverTooltip').style.display = 'none'; });
  el('statusRingWrap').addEventListener('click', (ev) => {
    ev.stopPropagation();
    el('ctxHoverTooltip').style.display = 'none';
    toggleComposerPopover('ctxUsagePopover');
  });
  el('btnCtxNewChat').addEventListener('click', () => {
    const curScope = getActiveSwDocScope();
    startNewConversationForScope(curScope.title === '全局未绑定文档' ? '' : curScope.title, curScope.path, '');
  });
  const promptBox = el('promptInput');
  const kindLabels = { Face: '面', Edge: '边线', Feature: '特征', Component: '零部件',
    Dimension: '尺寸', Sketch: '草图', Vertex: '顶点', Document: '文档', Entity: '实体' };
  const quickActions = [
    { name: 'new', description: '新建会话', run: () => el('btnNewSession').click() },
    { name: 'capture', description: '抓取当前选中', run: () => host({ type: 'capture_selection' }) },
    { name: 'refresh-skills', description: '刷新技能列表', run: () => host({ type: 'request_agent_skills' }) }
  ];
  let completion = null, references = [], webLinks = [], skills = [], commands = [];

  const WEB_URL_RE = /https?:\/\/[^\s<>"'()[\]{}，。！？、；：（）【】《》]+/gi;
  const WEB_DOMAIN_LABELS = {
    'github.com': 'GitHub',
    'feishu.cn': '飞书',
    'larksuite.com': 'Lark',
    'solidworks.com': 'SolidWorks',
    'szlcsc.com': '立创商城',
    'traceparts.com': 'TraceParts',
    'misumi-ec.com': '米思米',
    'misumi.com.cn': '米思米',
    'misumi.co.jp': '米思米',
    'docs.microsoft.com': 'Microsoft',
    'learn.microsoft.com': 'Microsoft',
    'stackoverflow.com': 'StackOverflow',
    'zhihu.com': '知乎',
    'bilibili.com': 'B站',
    'youtube.com': 'YouTube',
    'youtu.be': 'YouTube',
    'notion.so': 'Notion',
    'yuque.com': '语雀',
    'csdn.net': 'CSDN',
    'juejin.cn': '掘金',
    'mp.weixin.qq.com': '微信',
    'mcmaster.com': 'McMaster',
    'grabcad.com': 'GrabCAD',
    '3dcontentcentral.com': '3DCC',
    'arxiv.org': 'arXiv'
  };

  function truncateWebLabel(text, maxLen) {
    const limit = maxLen || 26;
    const clean = String(text || '').replace(/\s+/g, ' ').trim();
    if (clean.length <= limit) return clean;
    return clean.slice(0, limit - 1).trimEnd() + '…';
  }

  function resolveDomainLabel(host) {
    const h = String(host || '').toLowerCase().replace(/^www\./, '');
    if (WEB_DOMAIN_LABELS[h]) return WEB_DOMAIN_LABELS[h];
    if (h.includes('misumi')) return '米思米';
    if (h.endsWith('.feishu.cn')) return '飞书';
    if (h.endsWith('.larksuite.com')) return 'Lark';
    if (h.endsWith('.github.com') || h.endsWith('.github.io')) return 'GitHub';
    if (h.endsWith('.solidworks.com')) return 'SolidWorks';
    if (h.endsWith('.szlcsc.com')) return '立创商城';
    if (h.endsWith('.traceparts.com')) return 'TraceParts';
    const parts = h.split('.').filter(Boolean);
    if (parts.length >= 2) {
      const root = parts.length >= 3 && ['co', 'com', 'org', 'net', 'gov', 'edu'].includes(parts[parts.length - 2])
        ? parts[parts.length - 3]
        : parts[parts.length - 2];
      return root.charAt(0).toUpperCase() + root.slice(1);
    }
    return h || '网页';
  }

  function abbreviateWebUrl(rawUrl) {
    try {
      const u = new URL(rawUrl);
      const host = u.hostname.toLowerCase().replace(/^www\./, '');
      const site = resolveDomainLabel(host);
      const segs = u.pathname.split('/').filter(Boolean).map(s => {
        try { return decodeURIComponent(s); } catch (_) { return s; }
      });
      let slug = '';
      if (segs.length >= 2 && ['wiki', 'docx', 'docs', 'sheets', 'base', 'file', 'drive'].includes(segs[0].toLowerCase())) {
        slug = segs[0] + '/' + segs[1];
      } else if (segs.length > 0) {
        slug = segs[segs.length - 1].replace(/\.(html?|php|aspx?)$/i, '');
      }
      const label = slug ? `${site} · ${slug}` : site;
      return truncateWebLabel(label, 26);
    } catch (_) {
      return truncateWebLabel(String(rawUrl).replace(/^https?:\/\/(www\.)?/i, ''), 26);
    }
  }

  function matchWebUrls(text) {
    const out = [];
    WEB_URL_RE.lastIndex = 0;
    let m;
    while ((m = WEB_URL_RE.exec(text)) !== null) {
      let url = m[0];
      while (/[.,;:!?'"`]+$/.test(url)) url = url.slice(0, -1);
      if (url && /^https?:\/\//i.test(url)) {
        out.push({ start: m.index, end: m.index + url.length, url });
      }
    }
    return out;
  }

  function addWebLink(url) {
    const existing = webLinks.find(w => w.url === url);
    if (existing) return existing;
    const shortName = abbreviateWebUrl(url);
    const entry = { url, shortName, title: '', token: '[' + shortName + ']', upgraded: false };
    webLinks.push(entry);
    host({ type: 'resolve_web_title', url });
    return entry;
  }

  function removeWebLinkToken(token) {
    if (!token) return;
    const val = promptBox.value;
    const idx = val.indexOf(token);
    if (idx < 0) return;
    const end = idx + token.length;
    promptBox.setRangeText('', idx, end + (val[end] === ' ' ? 1 : 0), 'end');
  }

  function expandWebLinkToPrompt(entry) {
    const val = promptBox.value;
    const idx = entry.token ? val.indexOf(entry.token) : -1;
    if (idx >= 0) {
      promptBox.setRangeText(entry.url, idx, idx + entry.token.length, 'end');
    } else {
      const start = promptBox.selectionStart;
      const end = promptBox.selectionEnd;
      const needSpace = start > 0 && !/\s/.test(val[start - 1]);
      promptBox.setRangeText((needSpace ? ' ' : '') + entry.url, start, end, 'end');
    }
    webLinks = webLinks.filter(w => w !== entry);
    syncReferences();
    promptBox.focus();
  }

  function resetProfileCompletions(id) {
    if (id === state.settings.activeProfileId) return;
    skills = [];
    commands = [];
    state.lastConnInfo = null;
    references = references.filter(ref => !ref.skill);
    syncReferences();
    closeCompletion();
  }

  function selectionItem(item, idx) {
    const { documentTitle, documentPath, documentType, activeConfiguration, capturedAt, measurement } = state.selection;
    return { documentTitle, documentPath, documentType, activeConfiguration, capturedAt,
      nativeMeasure: measurement, ...item, name: item.name || '#' + (idx + 1) };
  }

  function entityKey(item) {
    return JSON.stringify([item.documentPath || item.documentTitle, item.activeConfiguration,
      item.persistRef || [item.kind, item.name, item.componentName, item.referencedPath, item.index]]);
  }

  function geometryLabel(item) {
    const g = item.geometry || {};
    if (g.diameterMm) return 'Ø' + Number(g.diameterMm.toFixed(2)) + 'mm';
    if (g.lengthMm) return 'L=' + Number(g.lengthMm.toFixed(2)) + 'mm';
    if (item.dimensions?.length) return item.dimensions.length + ' 尺寸';
    if (g.boundingBox?.sizeMm) {
      const s = g.boundingBox.sizeMm;
      return [s.dx, s.dy, s.dz].map(n => Number(Number(n).toFixed(1))).join('×') + 'mm';
    }
    return item.featureTypeName || item.referencedPath || item.documentTitle || '';
  }

  function closeCompletion() {
    if (!completion) return;
    completion.menu.hidden = true;
    completion.menu.replaceChildren();
    completion = null;
    promptBox.removeAttribute('aria-activedescendant');
    promptBox.removeAttribute('aria-controls');
  }

  function syncReferences() {
    const bar = el('composerContext');
    bar.replaceChildren();
    references = references.filter(ref => {
      // Exact token boundaries avoid keeping @Face1 attached after editing it to @Face10.
      let at = promptBox.value.indexOf(ref.token);
      while (at >= 0) {
        const end = at + ref.token.length;
        if ((!at || /[\s\p{P}]/u.test(promptBox.value[at - 1])) &&
            (end === promptBox.value.length || /[\s，。！？、,;:；：!?)]/.test(promptBox.value[end]))) break;
        at = promptBox.value.indexOf(ref.token, at + 1);
      }
      if (at < 0) return false;
      const pill = document.createElement('button');
      pill.className = 'context-pill';
      const label = ref.skill ? ref.token : (kindLabels[ref.item.kind] || ref.item.kind) + ' ' + ref.item.name;
      pill.title = ref.skill ? ref.skill.path : [label, geometryLabel(ref.item), ref.item.componentName].filter(Boolean).join(' · ');
      pill.setAttribute('aria-label', '移除引用 ' + label);
      pill.innerHTML = icon(ref.skill ? 'wrench' : 'box', 13) + '<span>' + escapeHtml(label) + '</span>' + icon('close', 11);
      pill.onclick = () => {
        closeCompletion();
        const end = at + ref.token.length;
        promptBox.setRangeText('', at, end + (promptBox.value[end] === ' ' ? 1 : 0), 'end');
        references = references.filter(r => r !== ref);
        syncReferences();
        promptBox.focus();
      };
      bar.appendChild(pill);
      return true;
    });
    webLinks.forEach(entry => {
      const pill = document.createElement('span');
      pill.className = 'context-pill web-link-pill';
      pill.title = entry.title && entry.title !== entry.shortName ? `${entry.title}\n${entry.url}` : entry.url;
      pill.setAttribute('data-url', entry.url);
      pill.innerHTML = icon('globe', 12) +
        '<span class="web-link-label">' + escapeHtml(entry.shortName) + '</span>' +
        '<button type="button" class="pill-mini-btn web-link-expand" title="展开为原始链接" aria-label="展开原始链接">' + icon('externalLink', 10) + '</button>' +
        '<button type="button" class="pill-mini-btn web-link-remove" title="移除链接" aria-label="移除链接 ' + escapeHtml(entry.shortName) + '">' + icon('close', 10) + '</button>';
      pill.querySelector('.web-link-expand').onclick = (ev) => {
        ev.stopPropagation();
        expandWebLinkToPrompt(entry);
      };
      pill.querySelector('.web-link-remove').onclick = (ev) => {
        ev.stopPropagation();
        removeWebLinkToken(entry.token);
        webLinks = webLinks.filter(w => w !== entry);
        syncReferences();
        promptBox.focus();
      };
      bar.appendChild(pill);
    });
    updateContextUsageGauge();
    updateComposerActionButtons();
  }

  function chooseCompletion(row) {
    const start = completion?.start ?? promptBox.selectionStart;
    const end = completion?.end ?? promptBox.selectionEnd;
    closeCompletion();
    let tokens = [];
    function add(ref) {
      const previous = references.find(r => r.key === ref.key);
      if (previous) return;
      const base = ref.token;
      for (let i = 2; references.some(r => r.token === ref.token); i++) ref.token = base + '#' + i;
      references.push(ref);
      tokens.push(ref.token);
    }
    if (row.items) {
      row.items.forEach(item => add({ item, key: entityKey(item), token: '@' + item.name }));
    } else if (row.skill) {
      add({ skill: row.skill, key: row.skill.path, token: '/' + row.skill.name });
    } else if (!row.run) tokens.push(row.label);
    const space = start && !/[\s\p{P}]/u.test(promptBox.value[start - 1]) ? ' ' : '';
    promptBox.setRangeText(tokens.length ? space + tokens.join(' ') + ' ' : '', start, end, 'end');
    syncReferences();
    promptBox.focus();
    if (row.run) row.run();
  }

  function highlightCompletion(index) {
    const { rows, menu } = completion;
    if (!rows.length) return;
    completion.index = (index + rows.length) % rows.length;
    const active = rows[completion.index].node;
    menu.querySelector('[aria-selected="true"]')?.setAttribute('aria-selected', 'false');
    active.setAttribute('aria-selected', 'true');
    promptBox.setAttribute('aria-activedescendant', active.id);
    active.scrollIntoView({ block: 'nearest' });
  }

  function showCompletion() {
    const end = promptBox.selectionEnd;
    const selected = completion?.rows[completion.index]?.label;
    const match = promptBox.value.slice(0, end).match(/(?:^|[\s\p{P}])(@[^\s@]*)$|(?:^|\s)(\/[^\s/]*)$/u);
    closeAllComposerPopovers();
    if (!match || end !== promptBox.selectionStart) return;
    const token = match[1] || match[2];
    const query = token.slice(1).toLowerCase();
    const menu = el(match[1] ? 'mentionPopover' : 'slashPopover');
    const rows = [];
    completion = { start: end - token.length, end, menu, rows, index: 0 };
    function heading(label) {
      const h = document.createElement('div');
      h.className = 'completion-heading';
      h.setAttribute('role', 'presentation');
      h.textContent = label;
      menu.appendChild(h);
    }
    function option(row) {
      const node = document.createElement('div');
      node.id = menu.id + '-' + rows.length;
      node.className = 'completion-row';
      node.setAttribute('role', 'option');
      node.setAttribute('aria-selected', 'false');
      node.title = row.skill?.path || row.geometry || row.detail || row.label;
      node.innerHTML = icon(row.icon || 'box', 15) + '<div class="completion-copy"><span>' +
        escapeHtml(row.label) + '</span><span class="completion-detail">' + escapeHtml(row.detail || '') +
        '</span></div>' + (row.geometry ? '<span class="chip-kind completion-geometry">' + escapeHtml(row.geometry) + '</span>' : '') +
        '<span class="chip-kind">' + escapeHtml(row.badge) + '</span>';
      node.onmousedown = e => e.preventDefault();
      node.onclick = () => chooseCompletion(row);
      rows.push({ ...row, node });
      menu.appendChild(node);
    }
    const matches = (...parts) => parts.join(' ').toLowerCase().includes(query);
    if (match[1]) {
      const items = (state.selection?.selections || []).map(selectionItem);
      heading(items.length ? '当前选中 · ' + items.length : '暂无选中对象');
      if (!items.length) option({ label: '立即抓取当前选中', badge: '抓取', icon: 'target', run: quickActions[1].run });
      if (items.length > 1 && matches('当前全部选中 all')) {
        option({ label: '当前全部选中 (' + items.length + ' 项)', items, badge: '全部' });
      }
      for (const item of items) {
        const kind = kindLabels[item.kind] || item.kind || '对象';
        const summary = geometryLabel(item);
        if (!matches(item.name, item.kind, kind, summary)) continue;
        const used = references.some(r => r.key === entityKey(item));
        option({ label: item.name, items: [item], badge: kind, icon: used ? 'check' : 'box',
          geometry: summary, detail: used ? '已引用' : item.componentName });
      }
      const doc = state.selection?.documentTitle;
      if (doc && matches(doc, '当前活动文档 document')) {
        option({ label: '当前活动文档 (' + doc + ')', badge: '文档',
          items: [selectionItem({ name: doc, kind: 'Document', nativeMeasure: undefined })] });
      }
    } else {
      const agent = state.lastConnInfo?.agentName || el('profileSelect').selectedOptions[0]?.textContent || 'ACP';
      function group(title, entries, badge, glyph) {
        const filtered = entries.filter(x => matches(x.name, x.description));
        if (!filtered.length && badge !== 'Skill') return;
        heading(title + ' (' + filtered.length + ')');
        filtered.sort((a, b) => Number(b.name.toLowerCase().startsWith(query)) - Number(a.name.toLowerCase().startsWith(query)));
        for (const entry of filtered) {
          option({ label: '/' + entry.name.replace(/^\//, ''), detail: entry.description,
            icon: glyph, badge: entry.source ? badge + ' · ' + entry.source : badge,
            skill: badge === 'Skill' ? entry : null, run: badge === '内置' ? entry.run : null });
        }
      }
      group('当前 Agent 可用 Skills · ' + agent, skills, 'Skill', 'wrench');
      group('ACP 运行时命令', commands, 'ACP', 'terminal');
      group('快捷操作', quickActions, '内置', 'zap');
    }
    if (!rows.length) heading('没有匹配项');
    menu.hidden = false;
    promptBox.setAttribute('aria-controls', menu.id);
    const exact = rows.findIndex(row => row.label.toLowerCase() === token.toLowerCase());
    const previous = rows.findIndex(row => row.label === selected);
    highlightCompletion(exact >= 0 ? exact : Math.max(0, previous));
  }

  const MAX_IMAGES = 6;
  const imageType = /^image\/(png|jpeg|webp|gif|bmp)$/i;
  let composerImages = [], pendingImages = 0;
  let imageWork = Promise.resolve();

  function renderComposerImages() {
    const strip = el('composerImages');
    strip.replaceChildren();
    composerImages.forEach((image, index) => {
      const card = document.createElement('div');
      card.className = 'composer-img-card';
      card.innerHTML = '<button type="button" class="composer-img-preview" aria-label="预览图片"><img alt=""></button>' +
        '<button type="button" class="composer-img-remove" aria-label="移除图片">' + icon('close', 12) + '</button>';
      card.title = `${image.name} · ${image.width}×${image.height} · ${Math.ceil(image.sizeBytes / 1024)} KB`;
      card.querySelector('img').src = image.dataUrl;
      card.firstElementChild.onclick = () => showLightbox(composerImages.map(i => ({
        src: i.dataUrl, kind: 'direct', name: i.name
      })), index);
      card.lastElementChild.onclick = () => {
        composerImages.splice(index, 1);
        renderComposerImages();
        promptBox.focus();
      };
      strip.appendChild(card);
    });
    updateComposerActionButtons();
  }

  function readImage(source) {
    if (source.path) {
      return new Promise((resolve, reject) => {
        const requestId = 'paste_' + (++imageReqSeq);
        pendingPasteReads.set(requestId, { resolve, reject });
        host({ type: 'load_local_image', requestId, path: source.path });
      });
    }
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => resolve(reader.result);
      reader.onerror = () => reject(reader.error);
      reader.readAsDataURL(source);
    });
  }

  const pendingPasteReads = new Map();
  async function prepareImage(source) {
    if (source.size > 20 * 1024 * 1024) throw new Error('原图不能超过 20 MB');
    let dataUrl = await readImage(source);
    let mimeType = dataUrl.slice(5, dataUrl.indexOf(';')).toLowerCase();
    if (!imageType.test(mimeType)) throw new Error('不支持的图片格式');
    const img = new Image();
    img.src = dataUrl;
    await img.decode();
    const scale = Math.min(1, 1920 / Math.max(img.naturalWidth, img.naturalHeight));
    const width = Math.max(1, Math.round(img.naturalWidth * scale));
    const height = Math.max(1, Math.round(img.naturalHeight * scale));
    if (scale < 1 || mimeType === 'image/bmp' || dataUrl.length > 4 * 1024 * 1024 ||
        (mimeType === 'image/png' && dataUrl.length > 2 * 1024 * 1024)) {
      const canvas = document.createElement('canvas');
      canvas.width = width;
      canvas.height = height;
      const ctx = canvas.getContext('2d');
      ctx.drawImage(img, 0, 0, width, height);
      dataUrl = canvas.toDataURL('image/png');
      if (dataUrl.length > 2 * 1024 * 1024) {
        ctx.globalCompositeOperation = 'destination-over';
        ctx.fillStyle = 'white';
        ctx.fillRect(0, 0, width, height);
        dataUrl = canvas.toDataURL('image/jpeg', 0.88);
      }
      mimeType = dataUrl.slice(5, dataUrl.indexOf(';'));
    }
    const base64Data = dataUrl.split(',')[1];
    const sizeBytes = base64Data.length * 3 / 4 - (base64Data.endsWith('==') ? 2 : base64Data.endsWith('=') ? 1 : 0);
    if (!sizeBytes || sizeBytes > 3 * 1024 * 1024) throw new Error('压缩后图片需小于 3 MB');
    const id = Array.from(crypto.getRandomValues(new Uint8Array(16)), b => b.toString(16).padStart(2, '0')).join('');
    return { id, name: source.name || '截图', mimeType, dataUrl, base64Data, width, height, sizeBytes };
  }

  function attachImages(sources) {
    const available = MAX_IMAGES - composerImages.length - pendingImages;
    if (sources.length > available) showToast('每轮最多 6 张图片');
    for (const source of sources.slice(0, Math.max(0, available))) {
      pendingImages++;
      imageWork = imageWork.then(async () => {
        try {
          const image = await prepareImage(source);
          composerImages.push(image);
          renderComposerImages();
        } catch (err) {
          showToast('图片读取失败：' + err.message);
        } finally { pendingImages--; }
      });
    }
    promptBox.focus();
  }

  function imageFiles(transfer) {
    const files = Array.from(transfer.files || []).filter(f => imageType.test(f.type));
    return files.length ? files : Array.from(transfer.items || [])
      .filter(i => i.kind === 'file' && imageType.test(i.type)).map(i => i.getAsFile()).filter(Boolean);
  }

  const composerBox = promptBox.closest('.composer-box');
  composerBox.addEventListener('dragover', e => {
    if (Array.from(e.dataTransfer.types || []).includes('Files')) e.preventDefault();
  });
  composerBox.addEventListener('drop', e => {
    const files = imageFiles(e.dataTransfer);
    if (files.length || e.dataTransfer.files?.length) e.preventDefault();
    if (files.length) attachImages(files);
  });
  el('btnPasteImages').onclick = () => host({ type: 'read_clipboard_image' });
  promptBox.addEventListener('paste', e => {
    const raw = e.clipboardData ? (e.clipboardData.getData('text/plain') || '') : '';
    const path = raw.trim().replace(/^"(.+)"$/, '$1');
    const localImage = /^[a-z]:[\\/][^\r\n"]+\.(png|jpe?g|gif|webp|bmp)$/i.test(path);
    if (!raw.trim() || localImage) {
      const files = e.clipboardData ? imageFiles(e.clipboardData) : [];
      if (files.length || localImage) {
        e.preventDefault();
        attachImages(files.length ? files : [{ path, name: getFilenameFromPath(path) }]);
      } else if (!e.clipboardData || !e.clipboardData.types?.length || Array.from(e.clipboardData.types).includes('Files')) {
        host({ type: 'read_clipboard_image' });
      }
      return;
    }
    if (!raw || !/https?:\/\//i.test(raw)) return;
    const matches = matchWebUrls(raw);
    if (!matches.length) return;
    // Check if clipboard content is purely URL(s) separated by whitespace/newlines
    let remainder = raw;
    for (let i = matches.length - 1; i >= 0; i--) {
      remainder = remainder.slice(0, matches[i].start) + remainder.slice(matches[i].end);
    }
    if (remainder.trim() === '') {
      e.preventDefault();
      matches.forEach(m => addWebLink(m.url));
      syncReferences();
      return;
    }
    // Mixed prose + URL(s): extract only long URLs (> 32 chars)
    const longMatches = matches.filter(m => m.url.length > 32);
    if (!longMatches.length) return;
    e.preventDefault();
    let transformed = raw;
    for (let i = longMatches.length - 1; i >= 0; i--) {
      const m = longMatches[i];
      const entry = addWebLink(m.url);
      transformed = transformed.slice(0, m.start) + entry.token + transformed.slice(m.end);
    }
    const start = promptBox.selectionStart;
    const end = promptBox.selectionEnd;
    promptBox.setRangeText(transformed, start, end, 'end');
    syncReferences();
  });
  promptBox.addEventListener('input', e => {
    syncReferences();
    if (!e.isComposing) showCompletion();
  });
  promptBox.addEventListener('compositionend', showCompletion);
  promptBox.addEventListener('click', closeCompletion);
  promptBox.addEventListener('blur', closeCompletion);
  document.addEventListener('pointerdown', e => {
    if (completion && e.target !== promptBox && !completion.menu.contains(e.target)) closeCompletion();
  });

  el('btnObsHistory').addEventListener('click', (ev) => {
    ev.stopPropagation();
    state.obsPartScope = '__current__';
    toggleComposerPopover('obsHistoryPopover');
    if (el('obsHistoryPopover').classList.contains('open')) setTimeout(() => el('obsSearchInput').focus(), 30);
  });
  el('obsSearchInput').addEventListener('input', renderObsHistoryPopover);
  el('btnObsScopeToggle').addEventListener('click', () => {
    const activeDoc = getActiveSwDocScope();
    state.obsPartScope = (state.obsPartScope === '__all__') ? (activeDoc.key !== '__global__' ? activeDoc.key : '__all__') : '__all__';
    renderObsHistoryPopover();
  });
  el('btnObsPartGroup').addEventListener('click', () => {
    closeAllComposerPopovers();
    promptCreateNewSessionGroup((state.activeConv && state.activeConv.id) || '');
  });

  el('btnThemeToggle').addEventListener('click', () => {
    if (!state.settings) return;
    const order = ['dark', 'light', 'system'];
    const cur = state.settings.themeMode || 'dark';
    const next = order[(order.indexOf(cur) + 1) % order.length];
    state.settings.themeMode = next;
    applyThemeMode(next);
    host({ type: 'save_settings', settings: state.settings });
    const names = { dark: '已切换至深色模式', light: '已切换至浅色模式', system: '已切换至跟随系统颜色' };
    showToast(names[next]);
  });

  el('btnQuickModalCancel').addEventListener('click', () => el('quickModal').classList.remove('open'));
  el('btnQuickModalConfirm').addEventListener('click', () => { if (state.modalCallback) state.modalCallback(); });
  el('quickModalInput').addEventListener('keydown', (e) => {
    if (e.key === 'Enter') { e.preventDefault(); if (state.modalCallback) state.modalCallback(); }
  });

  el('chkAutoSync').addEventListener('change', (e) => {
    if (state.settings) { state.settings.autoSyncSelection = e.target.checked; host({ type: 'save_settings', settings: state.settings }); }
  });
  el('btnCaptureSelection').addEventListener('click', () => host({ type: 'capture_selection' }));
  el('btnClearSelection').addEventListener('click', () => { state.selection.selections = []; renderSelectionChips(); });
  el('btnCloseInspector').addEventListener('click', () => el('inspectorBox').classList.remove('open'));
  el('btnReselectInSw').addEventListener('click', () => {
    const items = (state.selection && state.selection.selections) || [];
    const item = items[state.inspectedIndex];
    if (item && item.persistRef) host({ type: 'reselect_entity', persistRef: item.persistRef });
  });

  document.querySelectorAll('.quick-btn').forEach(b => {
    b.addEventListener('click', () => {
      closeAllComposerPopovers();
      const box = el('promptInput');
      box.value = b.getAttribute('data-prompt') + (box.value ? '\n' + box.value : '');
      syncReferences();
      box.focus();
    });
  });

  function captureComposerPrompt(choiceText) {
    const direct = typeof choiceText === 'string';
    const rawText = direct ? choiceText : el('promptInput').value;
    const text = direct ? choiceText : rawText.trim();
    if (!text && (direct || !hasComposerContent())) return null;
    const images = direct ? [] : composerImages.slice();

    const attach = el('chkAttachSelection').checked && state.selection && Array.isArray(state.selection.selections) && state.selection.selections.length > 0;
    closeCompletion();
    syncReferences();
    const rawReferences = direct ? [] : references.map(r => ({ ...r }));
    const rawWebLinks = direct ? [] : webLinks.map(w => ({ ...w }));
    const mentionedItems = direct ? [] : references.filter(r => r.item).map(r => r.item);
    const skillReferences = direct ? [] : references.filter(r => r.skill).map(({ skill }) => ({ name: skill.name, path: skill.path }));
    const sentWebLinks = direct ? [] : webLinks.map(w => ({ url: w.url, title: w.title || w.shortName, shortName: w.shortName }));
    const keys = new Set(mentionedItems.map(entityKey));
    const remaining = attach ? state.selection.selections.filter((item, idx) => !keys.has(entityKey(selectionItem(item, idx)))) : [];
    const snapshot = remaining.length ? { ...state.selection, selections: remaining, selectionCount: remaining.length } : null;
    const displayBadges = [...mentionedItems, ...remaining, ...skillReferences.map(s => ({ kind: 'Skill', name: s.name }))];

    if (!direct || el('promptInput').value === text) {
      el('promptInput').value = '';
      if (!direct) {
        webLinks = [];
        composerImages = [];
        renderComposerImages();
      }
      syncReferences();
    }

    return {
      id: `pq_${++state.queueSeq}_${Date.now()}`,
      text,
      rawText,
      selection: snapshot,
      mentionedItems,
      skillReferences,
      webLinks: sentWebLinks,
      images,
      rawReferences,
      rawWebLinks,
      displayBadges
    };
  }

  function dispatchPromptItem(item, convId) {
    if (!item) return;
    if (state.activeConv && state.selection && state.selection.documentTitle && !state.activeConv.documentTitle) {
      state.activeConv.documentTitle = state.selection.documentTitle;
      state.activeConv.documentPath = state.selection.documentPath || '';
    }
    const targetConvId = convId != null ? convId : ((state.activeConv && state.activeConv.id) || '');
    const refs = item.images.map(image => {
      const src = 'attachments/' + image.id + '.' + image.mimeType.split('/')[1];
      putImageCache(cacheKeyForPath(src), image);
      return { src, kind: 'local', name: image.name };
    });
    appendUserMessage(item.text || (refs.length ? '请查看附图' : ''), item.displayBadges || [], false, item.webLinks || [], refs);
    setBusy(true, 'CLI Agent 思考与执行中...');
    host({
      type: 'send_prompt',
      conversationId: targetConvId,
      text: item.text,
      ...(refs.length ? { images: item.images.map(({ id, name, mimeType, base64Data }) => ({ id, name, mimeType, data: base64Data })) } : {}),
      selection: item.selection,
      mentionedItems: item.mentionedItems || [],
      skillReferences: item.skillReferences || [],
      webLinks: item.webLinks || []
    });
  }

  function triggerInterruptSend(item, convKey) {
    const key = convKey || getActiveConvKey();
    state.queuePausedByConv[key] = false;
    state.pendingInterrupt = { convId: key, item };
    state.awaitingCancelForInterrupt = true;
    el('turnStateText').textContent = '正在中断当前回合并发送新消息...';
    renderPromptQueueBar();
    host({ type: 'cancel_turn' });
  }

  function handleManualStop() {
    if (!state.busy) return;
    const convKey = getActiveConvKey();
    state.awaitingCancelForInterrupt = false;
    state.pendingInterrupt = null;
    if (getQueueForConv(convKey).length > 0) {
      state.queuePausedByConv[convKey] = true;
    }
    renderPromptQueueBar();
    host({ type: 'cancel_turn' });
  }

  function settleTurn(cancelled) {
    const convKey = getActiveConvKey();
    setBusy(false, cancelled ? '已取消' : '完成');

    if (state.pendingInterrupt && state.connected) {
      const next = state.pendingInterrupt;
      state.pendingInterrupt = null;
      state.awaitingCancelForInterrupt = false;
      renderPromptQueueBar();
      dispatchPromptItem(next.item, next.convId === '__default__' ? '' : next.convId);
      return;
    }
    state.pendingInterrupt = null;
    state.awaitingCancelForInterrupt = false;

    const queue = getQueueForConv(convKey);
    if (!cancelled && !state.queuePausedByConv[convKey] && state.connected && queue.length > 0) {
      const next = queue.shift();
      renderPromptQueueBar();
      dispatchPromptItem(next, convKey === '__default__' ? '' : convKey);
      return;
    }

    if (cancelled && queue.length > 0) {
      state.queuePausedByConv[convKey] = true;
    }
    renderPromptQueueBar();
  }

  function sendPrompt(choiceText, opts) {
    const direct = typeof choiceText === 'string';
    if (!state.connected) return;
    if (!direct && pendingImages) {
      // Enter can arrive before FileReader/decode finishes. Never auto-send an edited draft.
      const work = imageWork, draft = promptBox.value, conv = getActiveConvKey();
      const expected = composerImages.length + pendingImages;
      work.then(() => {
        if (work === imageWork && draft === promptBox.value && conv === getActiveConvKey() &&
            composerImages.length === expected) sendPrompt(undefined, opts);
      });
      return;
    }

    const item = captureComposerPrompt(choiceText);
    if (!item) return;

    const convKey = getActiveConvKey();
    if (!state.busy) {
      state.queuePausedByConv[convKey] = false;
      dispatchPromptItem(item, convKey === '__default__' ? '' : convKey);
      return;
    }

    const baseMode = normalizeBusySendMode(state.busySendMode);
    const effectiveMode = (opts && opts.invertMode)
      ? (baseMode === 'interrupt' ? 'queue' : 'interrupt')
      : baseMode;

    if (effectiveMode === 'interrupt') {
      triggerInterruptSend(item, convKey);
    } else {
      getQueueForConv(convKey).push(item);
      renderPromptQueueBar();
      showToast(`已加入待发队列 (#${getQueueForConv(convKey).length})`);
    }
  }

  el('btnBusySendMode').addEventListener('click', () => {
    const next = normalizeBusySendMode(state.busySendMode) === 'interrupt' ? 'queue' : 'interrupt';
    applyBusySendMode(next, true);
    showToast(next === 'interrupt' ? '已切换为打断模式' : '已切换为队列模式');
  });
  el('btnClearQueue').addEventListener('click', () => {
    const convKey = getActiveConvKey();
    state.promptQueues[convKey] = [];
    state.queuePausedByConv[convKey] = false;
    renderPromptQueueBar();
    showToast('已清空当前会话待发队列');
  });

  el('btnSend').addEventListener('click', () => sendPrompt());
  el('promptInput').addEventListener('keydown', (e) => {
    if (e.isComposing || e.keyCode === 229) return;
    if (completion && ['ArrowUp', 'ArrowDown', 'Enter', 'Tab', 'Escape'].includes(e.key)) {
      e.preventDefault();
      const { rows, index } = completion;
      if (e.key === 'Escape') closeCompletion();
      else if (e.key.startsWith('Arrow')) highlightCompletion(index + (e.key === 'ArrowDown' ? 1 : -1));
      else if (rows.length) chooseCompletion(rows[index]);
      else closeCompletion();
      return;
    }
    if (['ArrowLeft', 'ArrowRight', 'Home', 'End'].includes(e.key)) closeCompletion();
    if (e.key === 'Escape') {
      const hadPopover = !!document.querySelector('.up-popover.open, .obs-popover.open, .drawer.open');
      if (hadPopover) {
        closeAllComposerPopovers();
      } else if (state.busy && !lightboxState.isOpen && !el('quickModal').classList.contains('open')) {
        e.preventDefault();
        handleManualStop();
      }
      return;
    }
    if (e.key === 'Enter' && !e.shiftKey) {
      e.preventDefault();
      const invertMode = state.busy && (e.altKey || (e.ctrlKey && e.shiftKey));
      sendPrompt(undefined, { invertMode });
    }
  });
  el('btnCancel').addEventListener('click', handleManualStop);

  el('btnSettings').addEventListener('click', openSettings);
  el('btnCloseSettings').addEventListener('click', () => el('settingsDrawer').classList.remove('open'));
  el('btnCancelSettings').addEventListener('click', () => el('settingsDrawer').classList.remove('open'));
  el('cfgProfileSelect').addEventListener('change', (e) => loadProfileIntoForm(e.target.value));
  el('btnUseDocDir').addEventListener('click', () => host({ type: 'request_doc_dir' }));
  el('btnFillMcpTemplate').addEventListener('click', () => {
    el('cfgMcpJson').value = JSON.stringify({
      mcpServers: {
        'solidworks-mcp': { command: 'python', args: ['C:/path/to/SolidworksMCP/server.py'], env: {} }
      }
    }, null, 2);
  });

  el('btnSaveSettings').addEventListener('click', () => {
    const mcpRaw = el('cfgMcpJson').value.trim();
    if (mcpRaw) {
      try { JSON.parse(mcpRaw); }
      catch (err) { alert('外部 MCP Servers JSON 格式有误：' + err.message); return; }
    }

    const pid = el('cfgProfileSelect').value;
    const p = state.settings.profiles.find(x => x.id === pid);
    if (p) {
      p.name = el('cfgName').value.trim() || p.name;
      p.command = el('cfgCommand').value.trim();
      p.args = el('cfgArgs').value.trim();
      const envObj = {};
      el('cfgEnv').value.split(/\r?\n/).forEach(line => {
        const idx = line.indexOf('=');
        if (idx > 0) envObj[line.slice(0, idx).trim()] = line.slice(idx + 1).trim();
      });
      p.env = envObj;
    }

    resetProfileCompletions(pid);
    state.settings.activeProfileId = pid;
    state.settings.workingDirectory = el('cfgCwd').value.trim();
    state.settings.mcpServersJson = mcpRaw || '{\n  "mcpServers": {}\n}';
    state.settings.allowClientFsAccess = el('cfgAllowFs').checked;
    state.settings.autoApprovePermissions = el('cfgAutoApprove').checked;
    state.settings.autoConnectLastCli = el('cfgAutoConnect').checked;
    state.settings.autoSwitchSessionByPart = el('cfgAutoSwitchByPart').checked;
    state.settings.themeMode = el('cfgThemeMode').value || 'dark';
    const nextBusyMode = el('cfgBusySendMode') ? el('cfgBusySendMode').value : state.busySendMode;
    state.settings.busySendMode = normalizeBusySendMode(nextBusyMode);

    applyThemeMode(state.settings.themeMode);
    applyBusySendMode(state.settings.busySendMode, false);
    try { if (window.localStorage) window.localStorage.setItem(BUSY_SEND_MODE_KEY, state.settings.busySendMode); } catch (_) {}
    renderProfiles();
    updateShieldAndModelToolbarUi();
    host({ type: 'save_settings', settings: state.settings });
    el('settingsDrawer').classList.remove('open');
    showToast('配置已保存');
  });

  el('btnLogs').addEventListener('click', () => el('logsDrawer').classList.add('open'));
  el('btnCloseLogs').addEventListener('click', () => el('logsDrawer').classList.remove('open'));
  el('btnClearLogs').addEventListener('click', () => { el('logList').innerHTML = ''; });
  document.addEventListener('keydown', (ev) => {
    if (lightboxState.isOpen) {
      if (ev.key === 'Escape') {
        ev.preventDefault();
        closeLightbox();
        return;
      }
      if (ev.key === 'ArrowLeft') {
        ev.preventDefault();
        stepLightbox(-1);
        return;
      }
      if (ev.key === 'ArrowRight') {
        ev.preventDefault();
        stepLightbox(1);
        return;
      }
    }
    if (ev.key === 'Escape') {
      closeTabContextMenu();
      closeAllComposerPopovers();
      el('quickModal').classList.remove('open');
      el('settingsDrawer').classList.remove('open');
      el('logsDrawer').classList.remove('open');
    }
  });
  window.addEventListener('resize', () => {
    closeTabContextMenu();
    el('ctxHoverTooltip').style.display = 'none';
  });

  // Receive messages from C# host
  if (window.chrome && window.chrome.webview) {
    window.chrome.webview.addEventListener('message', (event) => {
      const msg = typeof event.data === 'string' ? JSON.parse(event.data) : event.data;
      if (!msg || !msg.type) return;

      switch (msg.type) {
        case 'init_state':
          state.settings = msg.settings;
          applyThemeMode(state.settings && state.settings.themeMode);
          applyBusySendMode((state.settings && state.settings.busySendMode) || getStoredBusySendMode(), false);
          if (msg.memoryState) state.memoryState = msg.memoryState;
          renderProfiles();
          if (msg.selection) { state.selection = msg.selection; renderSelectionChips(); }
          if (msg.activeConversation) hydrateConversation(msg.activeConversation);
          else { refreshSessionTabsAndUsage(); renderPromptQueueBar(); }
          if (msg.willAutoConnect) {
            state.connecting = true;
            updateConnectionUi({ autoLabel: '正在自动连接上次使用的 CLI 工具...' });
          }
          break;

        case 'busy_send_mode_updated':
          applyBusySendMode(msg.mode, false);
          break;

        case 'agent_skills_updated':
          if (msg.profileId && msg.profileId !== state.settings?.activeProfileId) break;
          skills = msg.skills || [];
          if (completion?.menu.id === 'slashPopover') showCompletion();
          break;

        case 'selection_snapshot':
          state.selection = msg.selection || { selections: [] };
          renderSelectionChips();
          if (completion?.menu.id === 'mentionPopover') showCompletion();
          break;

        case 'conversation_loaded':
          if (msg.memoryState) state.memoryState = msg.memoryState;
          hydrateConversation(msg.conversation);
          if (msg.switchedByPart) showToast(`已切换至零件「${msg.switchedByPart}」的对话`);
          else if (msg.isNew) showToast('已开启新会话');
          break;

        case 'config_options_updated':
          if (Array.isArray(msg.configOptions)) state.configOptions = msg.configOptions;
          updateShieldAndModelToolbarUi();
          if (el('modelPopover').classList.contains('open')) renderModelPopover();
          if (el('permPopover').classList.contains('open')) renderPermPopover();
          break;

        case 'model_changed':
          if (state.sessionModels && msg.modelId) state.sessionModels.currentModelId = msg.modelId;
          if (Array.isArray(msg.configOptions)) state.configOptions = msg.configOptions;
          updateShieldAndModelToolbarUi();
          break;

        case 'mode_changed':
          if (state.sessionModes && msg.modeId) state.sessionModes.currentModeId = msg.modeId;
          updateShieldAndModelToolbarUi();
          break;

        case 'memory_state_updated':
          if (msg.memoryState) state.memoryState = msg.memoryState;
          refreshSessionTabsAndUsage();
          if (msg.toast) showToast(msg.toast);
          break;

        case 'agent_connected':
          commands = commands.filter(c => !c.sessionId || c.sessionId === msg.info?.sessionId);
          state.connecting = false;
          state.connected = true;
          if (msg.memoryState) state.memoryState = msg.memoryState;
          if (msg.profileId && state.settings) { state.settings.activeProfileId = msg.profileId; renderProfiles(); }
          if (state.activeConv && msg.info && msg.info.sessionId) state.activeConv.acpSessionId = msg.info.sessionId;
          setBusy(false, '已就绪');
          updateConnectionUi(msg.info);
          refreshSessionTabsAndUsage();
          if (!msg.isAutoConnect && (!state.activeConv || !Array.isArray(state.activeConv.entries) || state.activeConv.entries.length === 0)) {
            showToast(`已连接 ${msg.info.agentName || 'ACP Agent'}`);
          }
          break;

        case 'agent_disconnected':
          commands = [];
          state.lastConnInfo = null;
          state.connecting = false;
          state.connected = false;
          setBusy(false, '未连接');
          updateConnectionUi({ reason: msg.reason });
          scheduleSaveConversation(true);
          break;

        case 'session_update':
          handleSessionUpdate(msg.params);
          break;

        case 'permission_request':
          renderPermissionRequest(msg.requestKey, msg.params);
          break;

        case 'prompt_completed': {
          finishChoices();
          if (msg.usage) ingestNativeUsagePayload(msg.usage);
          if (msg.meta) ingestNativeUsagePayload(msg.meta);
          const wasCancelled = !!msg.cancelled || String(msg.stopReason || '').toLowerCase() === 'cancelled';
          settleTurn(wasCancelled);
          scheduleSaveConversation(true);
          break;
        }

        case 'prompt_cancelled':
          finishChoices();
          settleTurn(true);
          scheduleSaveConversation(true);
          break;

        case 'error':
          if (state.connecting) { state.connecting = false; state.connected = false; updateConnectionUi(); }
          state.pendingInterrupt = null;
          state.awaitingCancelForInterrupt = false;
          setBusy(false, '发生错误');
          renderPromptQueueBar();
          appendSystemMessage(msg.message || '操作失败', true);
          scheduleSaveConversation(true);
          break;

        case 'doc_dir_result':
          if (msg.dir) el('cfgCwd').value = msg.dir;
          else showToast('当前没有已保存的 SolidWorks 文档路径');
          break;

        case 'locate_entity_result':
          if (msg.ok) showToast(`已在模型中定位：${msg.matched || msg.query}`);
          else showToast(`未在当前模型特征树中找到「${msg.query}」`);
          break;

        case 'clipboard_image_files':
          if (msg.paths.length) attachImages(msg.paths.map(path => ({ path, name: getFilenameFromPath(path) })));
          else showToast('剪贴板中没有图片文件');
          break;
        case 'local_image_loaded':
          if (pendingPasteReads.has(msg.requestId)) {
            const read = pendingPasteReads.get(msg.requestId);
            pendingPasteReads.delete(msg.requestId);
            if (msg.ok) read.resolve(msg.dataUrl);
            else read.reject(new Error(msg.error));
            break;
          }
          handleLocalImageLoaded(msg);
          break;

        case 'web_title_resolved':
          if (msg.url && msg.title) {
            const match = webLinks.find(w => w.url === msg.url);
            if (match) {
              const cleanTitle = String(msg.title).replace(/\s+/g, ' ').trim();
              if (cleanTitle) {
                match.title = cleanTitle;
                match.shortName = truncateWebLabel(cleanTitle, 26);
                match.upgraded = true;
                syncReferences();
              }
            }
          }
          break;

        case 'open_local_file_result':
          if (!msg.ok && msg.error) showToast(msg.error);
          break;

        case 'log':
          appendLog(msg.category || 'info', msg.text || '');
          break;
      }
    });
  }

  host({ type: 'ui_ready' });
})();

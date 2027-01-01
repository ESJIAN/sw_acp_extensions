(function(global) {
  'use strict';

  function escapeHtml(s) {
    return String(s || '')
      .replace(/&/g, '&amp;')
      .replace(/</g, '&lt;')
      .replace(/>/g, '&gt;')
      .replace(/"/g, '&quot;');
  }

  // Strict low-level HTML tag allowlist (no scripts, iframes, styles with url/expression, or event handlers)
  const ALLOWED_HTML_TAGS = new Set([
    'b', 'strong', 'i', 'em', 'u', 's', 'del', 'sub', 'sup', 'mark', 'kbd', 'small',
    'br', 'hr', 'p', 'div', 'span', 'blockquote', 'code', 'pre',
    'ul', 'ol', 'li', 'h1', 'h2', 'h3', 'h4', 'h5', 'h6',
    'table', 'thead', 'tbody', 'tr', 'th', 'td', 'details', 'summary', 'a'
  ]);

  const IMAGE_EXT_RE = /\.(png|jpe?g|webp|gif|bmp|svg)(?:[?#][^\s)]*)?$/i;
  const DATA_IMAGE_RE = /^data:image\/(?:png|jpeg|jpg|webp|gif|bmp);base64,[A-Za-z0-9+/=\s]+$/i;
  const WINDOWS_PATH_RE = /^[a-zA-Z]:[\\/]/;
  const FILE_URI_RE = /^file:\/\//i;

  function isSafeHref(url) {
    const trimmed = String(url || '').trim();
    if (!trimmed) return false;
    if (/^(javascript|data|vbscript|file):/i.test(trimmed)) return false;
    return /^(https?:|mailto:|#)/i.test(trimmed);
  }

  function isSwLocateHref(url) {
    return /^(?:sw|solidworks):\/\/(?:locate|select)?\/?/i.test(String(url || '').trim());
  }

  function isLocalFileUrl(url) {
    const trimmed = String(url || '').trim();
    if (!trimmed) return false;
    if (FILE_URI_RE.test(trimmed)) return true;
    if (WINDOWS_PATH_RE.test(trimmed)) return true;
    return false;
  }

  function isSafeDataImageUrl(url) {
    return DATA_IMAGE_RE.test(String(url || '').trim());
  }

  function stripQueryHash(url) {
    const s = String(url || '');
    const q = s.indexOf('?');
    const h = s.indexOf('#');
    let end = s.length;
    if (q >= 0 && q < end) end = q;
    if (h >= 0 && h < end) end = h;
    return s.slice(0, end);
  }

  function safeDecodeUri(s) {
    try {
      return decodeURIComponent(s);
    } catch (_) {
      return String(s || '');
    }
  }

  function normalizeLocalPath(rawUrl) {
    let s = String(rawUrl || '').trim();
    if (!s) return '';
    // Strip wrapping angle brackets used in Markdown destination <file:///...>
    if (s.startsWith('<') && s.endsWith('>')) {
      s = s.slice(1, -1).trim();
    }
    if (!isLocalFileUrl(s)) return '';
    s = stripQueryHash(s);

    if (FILE_URI_RE.test(s)) {
      if (/^file:\/\/\//i.test(s)) {
        // file:///C:/... -> C:/...
        let rest = s.replace(/^file:\/\/\//i, '');
        rest = safeDecodeUri(rest);
        if (/^\/[a-zA-Z]:/.test(rest)) rest = rest.slice(1);
        return rest.replace(/\//g, '\\');
      }
      // file://C:/... or file://server/share/...
      let rest = s.replace(/^file:\/\//i, '');
      rest = safeDecodeUri(rest);
      if (/^[a-zA-Z]:[\\/]/.test(rest)) {
        return rest.replace(/\//g, '\\');
      }
      // UNC path: \\server\share\...
      return '\\\\' + rest.replace(/\//g, '\\');
    }

    return safeDecodeUri(s).replace(/\//g, '\\');
  }

  function getFilenameFromPath(rawPath) {
    const cleaned = stripQueryHash(safeDecodeUri(String(rawPath || '').trim()));
    if (!cleaned) return 'image';
    const parts = cleaned.split(/[\\/]/).filter(Boolean);
    return parts.length > 0 ? parts[parts.length - 1] : cleaned;
  }

  function isImageUrl(url) {
    const trimmed = String(url || '').trim();
    if (!trimmed) return false;
    if (isSafeDataImageUrl(trimmed)) return true;
    if (/^(javascript|vbscript|data):/i.test(trimmed)) return false;
    if (isLocalFileUrl(trimmed) || /^https?:\/\//i.test(trimmed)) {
      return IMAGE_EXT_RE.test(trimmed);
    }
    return false;
  }

  function isSafeImageSrc(url) {
    const trimmed = String(url || '').trim();
    if (!trimmed) return false;
    if (isSafeDataImageUrl(trimmed)) return true;
    if (/^(javascript|vbscript|data):/i.test(trimmed)) return false;
    if (isLocalFileUrl(trimmed)) return IMAGE_EXT_RE.test(trimmed);
    if (/^https?:\/\//i.test(trimmed)) return true;
    return false;
  }

  function inlineSvgIcon(name, size) {
    if (global.AcpIcons && typeof global.AcpIcons.icon === 'function') {
      return global.AcpIcons.icon(name, size);
    }
    const px = size || 13;
    const paths = {
      image: '<rect x="3" y="3" width="18" height="18" rx="2"/><circle cx="8.5" cy="8.5" r="1.5"/><polyline points="21 15 16 10 5 21"/>',
      file: '<path d="M14 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V8z"/><polyline points="14 2 14 8 20 8"/>'
    };
    const body = paths[name] || paths.file;
    return `<svg width="${px}" height="${px}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.85" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${body}</svg>`;
  }

  function buildImageCardHtml(item) {
    const src = String(item.src || '');
    const kind = item.kind === 'local' ? 'local' : 'direct';
    const name = String(item.name || getFilenameFromPath(src));
    const alt = String(item.alt || name);
    const escSrc = escapeHtml(src);
    const escName = escapeHtml(name);
    const escAlt = escapeHtml(alt);
    const imgIcon = inlineSvgIcon('image', 13);

    if (kind === 'local') {
      return (
        `<figure class="chat-img-card is-loading" data-img-src="${escSrc}" data-img-kind="local" data-img-name="${escName}" tabindex="0" role="button" aria-label="预览图片 ${escAlt}" title="点击放大预览：${escSrc}">` +
          `<div class="chat-img-frame">` +
            `<div class="chat-img-skeleton" aria-hidden="true">${inlineSvgIcon('image', 18)}<span>加载中...</span></div>` +
            `<img alt="${escAlt}" loading="lazy" />` +
          `</div>` +
          `<figcaption class="chat-img-caption">${imgIcon}<span class="chat-img-caption-text">${escName}</span></figcaption>` +
        `</figure>`
      );
    }

    return (
      `<figure class="chat-img-card" data-img-src="${escSrc}" data-img-kind="direct" data-img-name="${escName}" tabindex="0" role="button" aria-label="预览图片 ${escAlt}" title="点击放大预览：${escAlt}">` +
        `<div class="chat-img-frame">` +
          `<img src="${escSrc}" alt="${escAlt}" loading="lazy" />` +
        `</div>` +
        `<figcaption class="chat-img-caption">${imgIcon}<span class="chat-img-caption-text">${escName}</span></figcaption>` +
      `</figure>`
    );
  }

  function buildImageGridHtml(items) {
    if (!Array.isArray(items) || items.length === 0) return '';
    const count = items.length;
    const gridCountAttr = count === 1 ? '1' : 'multi';
    return `<div class="chat-img-grid" data-count="${gridCountAttr}">${items.map(buildImageCardHtml).join('')}</div>`;
  }

  function parseDestinationAt(str, openParenIdx) {
    if (str[openParenIdx] !== '(') return null;
    let i = openParenIdx + 1;
    while (i < str.length && str[i] === ' ') i++;
    if (i >= str.length) return null;

    if (str[i] === '<') {
      const closeAngle = str.indexOf('>', i + 1);
      if (closeAngle < 0) return null;
      const dest = str.slice(i + 1, closeAngle).trim();
      let j = closeAngle + 1;
      while (j < str.length && str[j] === ' ') j++;
      if (j < str.length && str[j] === ')') {
        return { url: dest, endIdx: j };
      }
      return null;
    }

    let depth = 0;
    const start = i;
    while (i < str.length) {
      const ch = str[i];
      if (ch === '\\' && i + 1 < str.length) { i += 2; continue; }
      if (ch === '(') { depth++; i++; continue; }
      if (ch === ')') {
        if (depth === 0) {
          const rawUrl = str.slice(start, i).trim();
          return { url: rawUrl, endIdx: i };
        }
        depth--;
        i++;
        continue;
      }
      if (ch === '\n' || ch === '\r') return null;
      i++;
    }
    return null;
  }

  function findClosingBracket(str, openBracketIdx) {
    let depth = 0;
    for (let i = openBracketIdx; i < str.length; i++) {
      const ch = str[i];
      if (ch === '\\' && i + 1 < str.length) { i++; continue; }
      if (ch === '[') depth++;
      else if (ch === ']') {
        depth--;
        if (depth === 0) return i;
      } else if (ch === '\n' || ch === '\r') {
        return -1;
      }
    }
    return -1;
  }

  function replaceMarkdownLinksAndImages(input, tokenBank, collector) {
    let out = '';
    let i = 0;
    const pushToken = (html) => {
      const key = `\x00HTML_${tokenBank.length}\x00`;
      tokenBank.push(html);
      return key;
    };

    const addUniqueImage = (item) => {
      if (!collector || !Array.isArray(collector.images)) return;
      const key = `${item.kind}:${item.src.toLowerCase()}`;
      if (!collector.seen) collector.seen = new Set();
      if (collector.seen.has(key)) return;
      collector.seen.add(key);
      collector.images.push(item);
    };

    while (i < input.length) {
      const isImg = input[i] === '!' && input[i + 1] === '[';
      const isLink = input[i] === '[';
      if (!isImg && !isLink) {
        out += input[i++];
        continue;
      }

      const bracketOpen = isImg ? i + 1 : i;
      const bracketClose = findClosingBracket(input, bracketOpen);
      if (bracketClose < 0 || input[bracketClose + 1] !== '(') {
        out += input[i++];
        continue;
      }

      const parsed = parseDestinationAt(input, bracketClose + 1);
      if (!parsed || !parsed.url) {
        out += input[i++];
        continue;
      }

      const label = input.slice(bracketOpen + 1, bracketClose);
      const rawUrl = parsed.url.trim();
      const nextIdx = parsed.endIdx + 1;

      if (isImg) {
        if (isSafeImageSrc(rawUrl)) {
          const isLocal = isLocalFileUrl(rawUrl);
          const resolvedSrc = isLocal ? normalizeLocalPath(rawUrl) : rawUrl;
          const displayName = label.trim() || getFilenameFromPath(resolvedSrc);
          const imgItem = {
            src: resolvedSrc,
            kind: isLocal ? 'local' : 'direct',
            name: displayName,
            alt: label.trim() || displayName,
            standalone: true
          };
          addUniqueImage(imgItem);
          // Mark token so standalone image lines can be grouped cleanly
          out += pushToken(`\x00IMG_STANDALONE_${buildImageCardHtml(imgItem)}\x00`);
        } else {
          // Blocked/unsafe image URL (e.g., javascript:, data:text/html) -> escape safely
          out += pushToken(`<span class="blocked-media">${escapeHtml(label || '已拦截不安全图片')}</span>`);
        }
        i = nextIdx;
        continue;
      }

      // Link syntax: [label](url)
      if (isSwLocateHref(rawUrl)) {
        const target = safeDecodeUri(rawUrl.replace(/^(?:sw|solidworks):\/\/(?:locate|select)?\/?/i, ''));
        out += pushToken(
          `<code class="sw-entity-ref" data-sw-target="${escapeHtml(target || label)}" title="点击在 SolidWorks 模型中定位">${escapeHtml(label)}</code>`
        );
        i = nextIdx;
        continue;
      }

      if (isImageUrl(rawUrl)) {
        const isLocal = isLocalFileUrl(rawUrl);
        const resolvedSrc = isLocal ? normalizeLocalPath(rawUrl) : rawUrl;
        const displayName = label.trim() || getFilenameFromPath(resolvedSrc);
        const imgItem = {
          src: resolvedSrc,
          kind: isLocal ? 'local' : 'direct',
          name: displayName,
          alt: displayName,
          standalone: false
        };
        addUniqueImage(imgItem);
        out += pushToken(
          `<button type="button" class="chat-img-chip" data-img-src="${escapeHtml(resolvedSrc)}" data-img-kind="${imgItem.kind}" data-img-name="${escapeHtml(displayName)}" title="点击预览图片：${escapeHtml(resolvedSrc)}">` +
            inlineSvgIcon('image', 12) +
            `<span>${escapeHtml(displayName)}</span>` +
          `</button>`
        );
        i = nextIdx;
        continue;
      }

      if (isLocalFileUrl(rawUrl)) {
        const resolvedPath = normalizeLocalPath(rawUrl);
        const displayName = label.trim() || getFilenameFromPath(resolvedPath);
        out += pushToken(
          `<button type="button" class="local-file-link" data-local-path="${escapeHtml(resolvedPath)}" title="点击打开本地文件：${escapeHtml(resolvedPath)}">` +
            inlineSvgIcon('file', 12) +
            `<span>${escapeHtml(displayName)}</span>` +
          `</button>`
        );
        i = nextIdx;
        continue;
      }

      if (isSafeHref(rawUrl)) {
        out += pushToken(`<a href="${escapeHtml(rawUrl)}" target="_blank" rel="noopener noreferrer">${escapeHtml(label)}</a>`);
        i = nextIdx;
        continue;
      }

      // Blocked unsafe URL (javascript:, vbscript:, data:text/html, etc.) -> plain escaped label only
      out += pushToken(escapeHtml(label));
      i = nextIdx;
    }

    return out;
  }

  // Known active SolidWorks entity resolver injected by app.js
  let knownEntitiesProvider = () => new Set();

  function setKnownEntitiesProvider(fn) {
    if (typeof fn === 'function') knownEntitiesProvider = fn;
  }

  const SW_ENTITY_PATTERN = new RegExp(
    [
      // Chinese SolidWorks feature/tree/annotation names
      '^(?:凸台-拉伸|切除-拉伸|旋转凸台|旋转切除|扫描|放样|草图|基准面|基准轴|圆角|倒角|筋|抽壳|拔模|阵列|线性阵列|圆周阵列|镜像|打孔|异型孔向导|包覆|折弯|边线法兰|基体法兰|配合|零件|装配体|工程图|焊件|曲线|实体|曲面|边界-凸台|边界-切除)[0-9_\\-\\s]*$',
      // Common Chinese standard planes
      '^(?:前视基准面|上视基准面|右视基准面|原点)$',
      // English SolidWorks feature/tree names
      '^(?:Boss-Extrude|Cut-Extrude|Revolve|Cut-Revolve|Sweep|Cut-Sweep|Loft|Sketch|3DSketch|Plane|Axis|Fillet|Chamfer|Rib|Shell|Draft|LPattern|CirPattern|Mirror|Hole Wizard|Wrap|Base-Flange|Edge-Flange|Mate|Coincident|Concentric|Parallel|Perpendicular|Tangent|Distance|Angle)[0-9_\\-\\s]*$',
      // Common English standard planes
      '^(?:Front Plane|Top Plane|Right Plane|Origin)$',
      // SolidWorks dimension reference like D1@Sketch1 or D2@凸台-拉伸1
      '^[A-Za-z][A-Za-z0-9_]*@[^\\s`]+$',
      // SolidWorks document filenames
      '^[^\\\\/:*?"<>|\\s]+\\.(?:sldprt|sldasm|slddrw)$'
    ].join('|'),
    'i'
  );

  function isLikelySolidWorksEntity(token) {
    const t = String(token || '').trim();
    if (!t || t.length > 96) return false;
    // Exclude obvious CLI flags, paths, JSON/code expressions
    if (/^[-/]/.test(t) || /[={}\[\]();]/.test(t) || /^\s*$/.test(t)) return false;

    try {
      const known = knownEntitiesProvider();
      if (known && known.size > 0) {
        if (known.has(t) || known.has(t.toLowerCase())) return true;
      }
    } catch (_) {}

    return SW_ENTITY_PATTERN.test(t);
  }

  function sanitizeSafeHtmlTokens(input, tokenBank) {
    return input.replace(/<\/?([a-zA-Z][a-zA-Z0-9]*)\b([^>]*)>/g, (full, tagName, rawAttrs) => {
      const lower = tagName.toLowerCase();
      if (!ALLOWED_HTML_TAGS.has(lower)) {
        return escapeHtml(full);
      }
      if (full.startsWith('</')) {
        const key = `\x00HTML_${tokenBank.length}\x00`;
        tokenBank.push(`</${lower}>`);
        return key;
      }

      let safeAttrStr = '';
      const attrRegex = /([a-zA-Z_:][-a-zA-Z0-9_:.]*)\s*(?:=\s*(?:"([^"]*)"|'([^']*)'|([^\s"'=<>`]+)))?/g;
      let m;
      while ((m = attrRegex.exec(rawAttrs)) !== null) {
        const aName = m[1].toLowerCase();
        const aVal = m[2] !== undefined ? m[2] : (m[3] !== undefined ? m[3] : (m[4] || ''));
        if (aName.startsWith('on')) continue;
        if (aName === 'href') {
          if (isSwLocateHref(aVal)) {
            const target = decodeURIComponent(aVal.replace(/^(?:sw|solidworks):\/\/(?:locate|select)?\/?/i, ''));
            safeAttrStr += ` href="#" class="sw-entity-ref" data-sw-target="${escapeHtml(target)}"`;
          } else if (isSafeHref(aVal)) {
            safeAttrStr += ` href="${escapeHtml(aVal)}" target="_blank" rel="noopener noreferrer"`;
          }
        } else if (aName === 'colspan' || aName === 'rowspan' || aName === 'align' || aName === 'open' || aName === 'title') {
          safeAttrStr += aVal ? ` ${aName}="${escapeHtml(aVal)}"` : ` ${aName}`;
        } else if (aName === 'style') {
          if (!/url\s*\(|expression\s*\(|javascript:|data:/i.test(aVal)) {
            safeAttrStr += ` style="${escapeHtml(aVal)}"`;
          }
        }
      }

      const selfClose = (lower === 'br' || lower === 'hr') ? ' /' : '';
      const key = `\x00HTML_${tokenBank.length}\x00`;
      tokenBank.push(`<${lower}${safeAttrStr}${selfClose}>`);
      return key;
    });
  }

  // ==================== Offline LaTeX -> W3C MathML Compiler ====================
  const LATEX_SYMBOLS = {
    alpha:'α', beta:'β', gamma:'γ', delta:'δ', epsilon:'ϵ', varepsilon:'ε', zeta:'ζ', eta:'η',
    theta:'θ', vartheta:'ϑ', iota:'ι', kappa:'κ', lambda:'λ', mu:'μ', nu:'ν', xi:'ξ',
    pi:'π', varpi:'ϖ', rho:'ρ', varrho:'ϱ', sigma:'σ', varsigma:'ς', tau:'τ', upsilon:'υ',
    phi:'ϕ', varphi:'φ', chi:'χ', psi:'ψ', omega:'ω',
    Gamma:'Γ', Delta:'Δ', Theta:'Θ', Lambda:'Λ', Xi:'Ξ', Pi:'Π', Sigma:'Σ', Upsilon:'Υ', Phi:'Φ', Psi:'Ψ', Omega:'Ω',
    infty:'∞', nabla:'∇', partial:'∂', hbar:'ℏ', ell:'ℓ', wp:'℘', Re:'ℜ', Im:'ℑ', aleph:'ℵ',
    emptyset:'∅', varnothing:'∅', angle:'∠', measuredangle:'∡', triangle:'△', bigtriangleup:'△',
    forall:'∀', exists:'∃', nexists:'∄', neg:'¬', lnot:'¬', top:'⊤', bot:'⊥',
    prime:'′', circ:'∘', degree:'°', bullet:'∙', cdot:'⋅', times:'×', div:'÷', pm:'±', mp:'∓',
    ast:'∗', star:'⋆', oplus:'⊕', ominus:'⊖', otimes:'⊗', odot:'⊙', dagger:'†', ddagger:'‡',
    leq:'≤', le:'≤', geq:'≥', ge:'≥', neq:'≠', ne:'≠', approx:'≈', simeq:'≃', sim:'∼', cong:'≅', equiv:'≡',
    propto:'∝', ll:'≪', gg:'≫', prec:'≺', succ:'≻', preceq:'⪯', succeq:'⪰',
    in:'∈', notin:'∉', ni:'∋', subset:'⊂', supset:'⊃', subseteq:'⊆', supseteq:'⊇',
    cup:'∪', cap:'∩', setminus:'∖', mid:'∣', parallel:'∥', perp:'⊥',
    land:'∧', wedge:'∧', lor:'∨', vee:'∨',
    to:'→', rightarrow:'→', leftarrow:'←', gets:'←', leftrightarrow:'↔',
    Rightarrow:'⇒', implies:'⟹', Leftarrow:'⇐', impliedby:'⟸', Leftrightarrow:'⇔', iff:'⟺',
    mapsto:'↦', longrightarrow:'⟶', longleftarrow:'⟵', longmapsto:'⟼',
    uparrow:'↑', downarrow:'↓', updownarrow:'↕', Uparrow:'⇑', Downarrow:'⇓',
    nearrow:'↗', searrow:'↘', swarrow:'↙', nwarrow:'↖', harpoonup:'⇀', rightharpoonup:'⇀',
    dots:'…', ldots:'…', cdots:'⋯', vdots:'⋮', ddots:'⋱',
    langle:'⟨', rangle:'⟩', lfloor:'⌊', rfloor:'⌋', lceil:'⌈', rceil:'⌉',
    vert:'|', Vert:'‖', backslash:'\\', '%':'%', '_':'_', '&':'&', '#':'#', '$':'$', '{':'{', '}':'}'
  };

  const LATEX_OPERATORS = new Set([
    '±','∓','×','÷','⋅','∗','⋆','⊕','⊖','⊗','⊙','≤','≥','≠','≈','≃','∼','≅','≡','∝','≪','≫',
    '∈','∉','∋','⊂','⊃','⊆','⊇','∪','∩','∖','∣','∥','⊥','∧','∨',
    '→','←','↔','⇒','⟹','⇐','⟸','⇔','⟺','↦','⟶','⟵','⟼','↑','↓','↕','⇑','⇓','↗','↘','↙','↖'
  ]);

  const LATEX_BIG_OPS = {
    sum: { ch: '∑', underOver: true },
    prod: { ch: '∏', underOver: true },
    coprod: { ch: '∐', underOver: true },
    bigcup: { ch: '⋃', underOver: true },
    bigcap: { ch: '⋂', underOver: true },
    bigoplus: { ch: '⨁', underOver: true },
    bigotimes: { ch: '⨂', underOver: true },
    bigsqcup: { ch: '⨆', underOver: true },
    bigvee: { ch: '⋁', underOver: true },
    bigwedge: { ch: '⋀', underOver: true },
    int: { ch: '∫', underOver: false },
    iint: { ch: '∬', underOver: false },
    iiint: { ch: '∭', underOver: false },
    oint: { ch: '∮', underOver: false }
  };

  const LATEX_FUNCTIONS = new Set([
    'sin','cos','tan','cot','sec','csc','arcsin','arccos','arctan','sinh','cosh','tanh','coth',
    'ln','log','exp','det','dim','ker','hom','arg','deg','gcd','lcm','Pr','erf','sgn','tr'
  ]);

  const LATEX_LIMIT_FUNCS = new Set(['lim','limsup','liminf','max','min','sup','inf','argmax','argmin']);

  const LATEX_ACCENTS = {
    vec: { ch: '→', stretchy: false },
    overrightarrow: { ch: '→', stretchy: true },
    overleftarrow: { ch: '←', stretchy: true },
    hat: { ch: '^', stretchy: false },
    widehat: { ch: '^', stretchy: true },
    bar: { ch: '¯', stretchy: false },
    overline: { ch: '¯', stretchy: true },
    tilde: { ch: '~', stretchy: false },
    widetilde: { ch: '~', stretchy: true },
    dot: { ch: '˙', stretchy: false },
    ddot: { ch: '¨', stretchy: false },
    breve: { ch: '˘', stretchy: false },
    check: { ch: 'ˇ', stretchy: false }
  };

  const DOUBLE_STRUCK_MAP = { C:'ℂ', H:'ℍ', N:'ℕ', P:'ℙ', Q:'ℚ', R:'ℝ', Z:'ℤ' };

  // Stable formulas recur on every frame as the active response grows.
  const mathCache = new Map();
  function compileLatexToMathML(latexSrc, displayMode) {
    const key = (displayMode ? 'D' : 'I') + latexSrc;
    if (mathCache.has(key)) return mathCache.get(key);
    const html = renderFormula(latexSrc, displayMode);
    if (key.length <= 2048 && html.length <= 8192) {
      if (mathCache.size >= 256) mathCache.delete(mathCache.keys().next().value);
      mathCache.set(key, html);
    }
    return html;
  }

  function renderFormula(latexSrc, displayMode) {
    const src = String(latexSrc || '').trim();
    if (!src) return '';
    let pos = 0;

    function skipSpaces() {
      while (pos < src.length && /\s/.test(src[pos])) pos++;
    }

    function readRawBraceText() {
      skipSpaces();
      if (pos < src.length && src[pos] === '{') {
        pos++;
        let depth = 1;
        const start = pos;
        while (pos < src.length && depth > 0) {
          if (src[pos] === '\\' && pos + 1 < src.length) { pos += 2; continue; }
          if (src[pos] === '{') depth++;
          else if (src[pos] === '}') depth--;
          pos++;
        }
        return src.slice(start, depth === 0 ? pos - 1 : pos);
      }
      if (pos < src.length) return src[pos++];
      return '';
    }

    function readOptionalBracketMath() {
      skipSpaces();
      if (pos < src.length && src[pos] === '[') {
        pos++;
        const inner = parseExpr((ch) => ch === ']');
        if (pos < src.length && src[pos] === ']') pos++;
        return inner;
      }
      return null;
    }

    function readDelimToken() {
      skipSpaces();
      if (pos >= src.length) return '';
      if (src[pos] === '\\') {
        pos++;
        if (pos >= src.length) return '';
        if (!/[a-zA-Z]/.test(src[pos])) {
          const c = src[pos++];
          return c === '|' ? '‖' : c;
        }
        const start = pos;
        while (pos < src.length && /[a-zA-Z]/.test(src[pos])) pos++;
        const cmd = src.slice(start, pos);
        if (cmd === 'lbrace') return '{';
        if (cmd === 'rbrace') return '}';
        return LATEX_SYMBOLS[cmd] || '';
      }
      const ch = src[pos++];
      return ch === '.' ? '' : ch;
    }

    function readArgMath() {
      const node = parseAtom();
      return node ? node.xml : '<mrow></mrow>';
    }

    function parseMatrixEnv(envName) {
      const rows = [];
      let curRow = [];
      while (pos < src.length) {
        const cellXml = parseExpr((ch, rem) => ch === '&' || rem.startsWith('\\\\') || rem.startsWith('\\end{'));
        curRow.push(cellXml);
        if (pos >= src.length) break;
        if (src[pos] === '&') {
          pos++;
        } else if (src.startsWith('\\\\', pos)) {
          pos += 2;
          skipSpaces();
          if (pos < src.length && src[pos] === '[') {
            while (pos < src.length && src[pos] !== ']') pos++;
            if (pos < src.length) pos++;
          }
          rows.push(curRow);
          curRow = [];
        } else if (src.startsWith('\\end{', pos)) {
          pos += 5;
          while (pos < src.length && src[pos] !== '}') pos++;
          if (pos < src.length) pos++;
          break;
        } else {
          break;
        }
      }
      if (curRow.length > 1 || (curRow.length === 1 && curRow[0] !== '')) rows.push(curRow);

      const isCases = envName === 'cases' || envName === 'dcases';
      const isAligned = /^align|^split$/.test(envName);

      const mtrs = rows.map(r => {
        const mtds = r.map((cell, cIdx) => {
          let alignStyle = '';
          if (isCases) alignStyle = ' style="text-align:left;padding:2px 6px 2px 0;"';
          else if (isAligned) alignStyle = cIdx % 2 === 0 ? ' style="text-align:right;padding:2px 2px;"' : ' style="text-align:left;padding:2px 2px;"';
          return `<mtd${alignStyle}><mrow>${cell}</mrow></mtd>`;
        }).join('');
        return `<mtr>${mtds}</mtr>`;
      }).join('');

      const tableXml = `<mtable>${mtrs}</mtable>`;
      let openF = '', closeF = '';
      if (envName === 'pmatrix') { openF = '('; closeF = ')'; }
      else if (envName === 'bmatrix') { openF = '['; closeF = ']'; }
      else if (envName === 'Bmatrix') { openF = '{'; closeF = '}'; }
      else if (envName === 'vmatrix') { openF = '|'; closeF = '|'; }
      else if (envName === 'Vmatrix') { openF = '‖'; closeF = '‖'; }
      else if (isCases) { openF = '{'; closeF = ''; }

      if (openF || closeF) {
        return `<mrow>${openF ? `<mo stretchy="true">${escapeHtml(openF)}</mo>` : ''}${tableXml}${closeF ? `<mo stretchy="true">${escapeHtml(closeF)}</mo>` : ''}</mrow>`;
      }
      return tableXml;
    }

    function parseAtom() {
      skipSpaces();
      if (pos >= src.length) return null;
      const ch = src[pos];
      if (ch === '}') return null;

      if (ch === '{') {
        pos++;
        const inner = parseExpr((c) => c === '}');
        if (pos < src.length && src[pos] === '}') pos++;
        return { xml: `<mrow>${inner}</mrow>`, underOver: false };
      }

      if (ch === '\\') {
        pos++;
        if (pos >= src.length) return { xml: '', underOver: false };
        if (!/[a-zA-Z]/.test(src[pos])) {
          const sym = src[pos++];
          if (sym === ',') return { xml: '<mspace width="0.17em"/>', underOver: false };
          if (sym === ':' || sym === '>') return { xml: '<mspace width="0.22em"/>', underOver: false };
          if (sym === ';') return { xml: '<mspace width="0.28em"/>', underOver: false };
          if (sym === '!') return { xml: '', underOver: false };
          if (sym === ' ') return { xml: '<mspace width="0.33em"/>', underOver: false };
          if (sym === '|') return { xml: '<mo>‖</mo>', underOver: false };
          if (LATEX_SYMBOLS[sym]) return { xml: `<mo>${escapeHtml(LATEX_SYMBOLS[sym])}</mo>`, underOver: false };
          return { xml: `<mo>${escapeHtml(sym)}</mo>`, underOver: false };
        }

        const start = pos;
        while (pos < src.length && /[a-zA-Z]/.test(src[pos])) pos++;
        const cmd = src.slice(start, pos);

        if (cmd === 'quad') return { xml: '<mspace width="1em"/>', underOver: false };
        if (cmd === 'qquad') return { xml: '<mspace width="2em"/>', underOver: false };
        if (cmd === 'displaystyle' || cmd === 'textstyle' || cmd === 'scriptstyle' || cmd === 'limits' || cmd === 'nolimits') {
          return { xml: '', underOver: false, modifier: cmd };
        }
        if (cmd === 'frac' || cmd === 'dfrac' || cmd === 'tfrac' || cmd === 'cfrac') {
          const num = readArgMath();
          const den = readArgMath();
          const fracXml = `<mfrac><mrow>${num}</mrow><mrow>${den}</mrow></mfrac>`;
          return { xml: cmd === 'dfrac' ? `<mstyle displaystyle="true">${fracXml}</mstyle>` : fracXml, underOver: false };
        }
        if (cmd === 'binom' || cmd === 'dbinom' || cmd === 'tbinom') {
          const n = readArgMath();
          const k = readArgMath();
          return { xml: `<mrow><mo stretchy="true">(</mo><mfrac linethickness="0"><mrow>${n}</mrow><mrow>${k}</mrow></mfrac><mo stretchy="true">)</mo></mrow>`, underOver: false };
        }
        if (cmd === 'sqrt') {
          const deg = readOptionalBracketMath();
          const rad = readArgMath();
          return { xml: deg !== null ? `<mroot><mrow>${rad}</mrow><mrow>${deg}</mrow></mroot>` : `<msqrt><mrow>${rad}</mrow></msqrt>`, underOver: false };
        }
        if (cmd === 'left') {
          const openD = readDelimToken();
          const inner = parseExpr((_, rem) => rem.startsWith('\\right'));
          let closeD = '';
          if (src.startsWith('\\right', pos)) { pos += 6; closeD = readDelimToken(); }
          return { xml: `<mrow>${openD ? `<mo stretchy="true">${escapeHtml(openD)}</mo>` : ''}${inner}${closeD ? `<mo stretchy="true">${escapeHtml(closeD)}</mo>` : ''}</mrow>`, underOver: false };
        }
        if (cmd === 'begin') {
          const env = readRawBraceText().trim();
          return { xml: parseMatrixEnv(env), underOver: false };
        }
        if (cmd === 'text' || cmd === 'textrm' || cmd === 'textup' || cmd === 'textbf' || cmd === 'textit' || cmd === 'texttt') {
          const rawTxt = readRawBraceText();
          const styleAttr = cmd === 'textbf' ? ' style="font-weight:bold;"' : (cmd === 'textit' ? ' style="font-style:italic;"' : '');
          return { xml: `<mtext${styleAttr}>${escapeHtml(rawTxt)}</mtext>`, underOver: false };
        }
        if (cmd === 'mathrm' || cmd === 'operatorname') {
          const rawTxt = readRawBraceText();
          return { xml: `<mi mathvariant="normal">${escapeHtml(rawTxt)}</mi>`, underOver: cmd === 'operatorname' && displayMode };
        }
        if (cmd === 'mathbf' || cmd === 'boldsymbol' || cmd === 'bm') {
          return { xml: `<mstyle mathvariant="bold">${readArgMath()}</mstyle>`, underOver: false };
        }
        if (cmd === 'mathit' || cmd === 'mathcal' || cmd === 'mathsf' || cmd === 'mathtt') {
          return { xml: `<mrow>${readArgMath()}</mrow>`, underOver: false };
        }
        if (cmd === 'mathbb') {
          const rawTxt = readRawBraceText().trim();
          const mapped = rawTxt.split('').map(c => DOUBLE_STRUCK_MAP[c] || c).join('');
          return { xml: `<mi>${escapeHtml(mapped)}</mi>`, underOver: false };
        }
        if (cmd === 'boxed') {
          return { xml: `<mrow class="math-boxed">${readArgMath()}</mrow>`, underOver: false };
        }
        if (cmd === 'color' || cmd === 'textcolor') {
          const col = readRawBraceText().replace(/[^#a-zA-Z0-9(),.% -]/g, '');
          return { xml: `<mstyle style="color:${escapeHtml(col)}">${readArgMath()}</mstyle>`, underOver: false };
        }
        if (cmd === 'underline') return { xml: `<munder><mrow>${readArgMath()}</mrow><mo stretchy="true">_</mo></munder>`, underOver: false };
        if (cmd === 'overbrace') return { xml: `<mover><mrow>${readArgMath()}</mrow><mo stretchy="true">⏞</mo></mover>`, underOver: true };
        if (cmd === 'underbrace') return { xml: `<munder><mrow>${readArgMath()}</mrow><mo stretchy="true">⏟</mo></munder>`, underOver: true };
        if (cmd === 'xrightarrow' || cmd === 'xleftarrow') {
          const sub = readOptionalBracketMath();
          const sup = readArgMath();
          const arr = cmd === 'xrightarrow' ? '⟶' : '⟵';
          return { xml: sub !== null ? `<munderover><mo stretchy="true">${arr}</mo><mrow>${sub}</mrow><mrow>${sup}</mrow></munderover>` : `<mover><mo stretchy="true">${arr}</mo><mrow>${sup}</mrow></mover>`, underOver: false };
        }
        if (LATEX_ACCENTS[cmd]) {
          const acc = LATEX_ACCENTS[cmd];
          return { xml: `<mover accent="true"><mrow>${readArgMath()}</mrow><mo stretchy="${acc.stretchy ? 'true' : 'false'}">${acc.ch}</mo></mover>`, underOver: false };
        }
        if (LATEX_BIG_OPS[cmd]) {
          const bop = LATEX_BIG_OPS[cmd];
          return { xml: `<mo largeop="true" movablelimits="true">${bop.ch}</mo>`, underOver: bop.underOver && displayMode };
        }
        if (LATEX_LIMIT_FUNCS.has(cmd)) {
          const label = cmd === 'limsup' ? 'lim sup' : (cmd === 'liminf' ? 'lim inf' : cmd);
          return { xml: `<mo movablelimits="true">${label}</mo>`, underOver: displayMode };
        }
        if (LATEX_FUNCTIONS.has(cmd)) {
          return { xml: `<mi mathvariant="normal">${escapeHtml(cmd.trim())}</mi>`, underOver: false };
        }
        if (cmd === 'not' && src.startsWith('\\in', pos)) {
          pos += 3;
          return { xml: '<mo>∉</mo>', underOver: false };
        }
        if (LATEX_SYMBOLS[cmd]) {
          const sym = LATEX_SYMBOLS[cmd];
          return LATEX_OPERATORS.has(sym) ? { xml: `<mo>${escapeHtml(sym)}</mo>`, underOver: false } : { xml: `<mi>${escapeHtml(sym)}</mi>`, underOver: false };
        }
        return { xml: `<mi>${escapeHtml(cmd)}</mi>`, underOver: false };
      }

      if (/[0-9]/.test(ch)) {
        const start = pos;
        while (pos < src.length && /[0-9.]/.test(src[pos])) pos++;
        return { xml: `<mn>${escapeHtml(src.slice(start, pos))}</mn>`, underOver: false };
      }
      if (/[a-zA-Z]/.test(ch)) {
        pos++;
        return { xml: `<mi>${ch}</mi>`, underOver: false };
      }

      pos++;
      if (/[\u4e00-\u9fff]/.test(ch)) {
        const start = pos - 1;
        while (pos < src.length && /[\u4e00-\u9fff]/.test(src[pos])) pos++;
        return { xml: `<mtext>${escapeHtml(src.slice(start, pos))}</mtext>`, underOver: false };
      }
      return { xml: `<mo>${escapeHtml(ch)}</mo>`, underOver: false };
    }

    function parseScriptedTerm() {
      const base = parseAtom();
      if (!base) return null;
      let useUnderOver = !!base.underOver;
      let subXml = null;
      let supXml = null;

      skipSpaces();
      let primes = '';
      while (pos < src.length && src[pos] === "'") { primes += '′'; pos++; }
      if (primes) supXml = `<mo>${primes}</mo>`;

      while (pos < src.length) {
        skipSpaces();
        if (src.startsWith('\\limits', pos)) { pos += 7; useUnderOver = true; continue; }
        if (src.startsWith('\\nolimits', pos)) { pos += 9; useUnderOver = false; continue; }
        if (src[pos] === '_' && subXml === null) { pos++; subXml = readArgMath(); }
        else if (src[pos] === '^' && supXml === null) { pos++; const ns = readArgMath(); supXml = supXml ? `${supXml}${ns}` : ns; }
        else break;
      }

      if (subXml !== null && supXml !== null) {
        const tag = useUnderOver ? 'munderover' : 'msubsup';
        return `<${tag}>${base.xml}<mrow>${subXml}</mrow><mrow>${supXml}</mrow></${tag}>`;
      }
      if (subXml !== null) {
        const tag = useUnderOver ? 'munder' : 'msub';
        return `<${tag}>${base.xml}<mrow>${subXml}</mrow></${tag}>`;
      }
      if (supXml !== null) {
        const tag = useUnderOver ? 'mover' : 'msup';
        return `<${tag}>${base.xml}<mrow>${supXml}</mrow></${tag}>`;
      }
      return base.xml;
    }

    function parseExpr(shouldStop) {
      const leftParts = [];
      let overRightParts = null;
      while (pos < src.length) {
        skipSpaces();
        if (pos >= src.length) break;
        const rem = src.slice(pos);
        if (shouldStop && shouldStop(src[pos], rem)) break;
        if (src[pos] === '}') break;
        if (rem.startsWith('\\over') && (pos + 5 >= src.length || !/[a-zA-Z]/.test(src[pos + 5]))) {
          pos += 5;
          overRightParts = [];
          continue;
        }
        const term = parseScriptedTerm();
        if (term === null) break;
        if (overRightParts !== null) overRightParts.push(term);
        else leftParts.push(term);
      }
      if (overRightParts !== null) return `<mfrac><mrow>${leftParts.join('')}</mrow><mrow>${overRightParts.join('')}</mrow></mfrac>`;
      return leftParts.join('');
    }

    try {
      const innerXml = parseExpr(null);
      if (displayMode) {
        return `<div class="math-block" title="${escapeHtml(src)}"><math xmlns="http://www.w3.org/1998/Math/MathML" display="block"><mrow>${innerXml}</mrow></math></div>`;
      }
      return `<span class="math-inline" title="${escapeHtml(src)}"><math xmlns="http://www.w3.org/1998/Math/MathML" display="inline"><mrow>${innerXml}</mrow></math></span>`;
    } catch (_) {
      return `<code>${escapeHtml(src)}</code>`;
    }
  }

  function formatInlineMarkdown(line, tokenBank, mathBank, collector) {
    // 1. Protect inline `code` spans. Only tag as clickable SolidWorks entity ref when clearly matched!
    let s = line.replace(/`([^`\n]+)`/g, (_, code) => {
      const key = `\x00HTML_${tokenBank.length}\x00`;
      const trimmedCode = code.trim();
      if (isLikelySolidWorksEntity(trimmedCode)) {
        tokenBank.push(
          `<code class="sw-entity-ref" data-sw-target="${escapeHtml(trimmedCode)}" title="点击在 SolidWorks 模型中定位此特征 / 零件">${escapeHtml(code)}</code>`
        );
      } else {
        tokenBank.push(`<code>${escapeHtml(code)}</code>`);
      }
      return key;
    });

    // 2. Restore math placeholders
    if (mathBank && mathBank.length > 0) {
      s = s.replace(/\x00MATH_(\d+)\x00/g, (_, mIdx) => {
        const key = `\x00HTML_${tokenBank.length}\x00`;
        tokenBank.push(mathBank[Number(mIdx)] || '');
        return key;
      });
    }

    // 3. Protect inline LaTeX
    s = s.replace(/\\\((.+?)\\\)/g, (_, expr) => {
      const key = `\x00HTML_${tokenBank.length}\x00`;
      tokenBank.push(compileLatexToMathML(expr, false));
      return key;
    });

    s = s.replace(/(^|[^\\$])\$(?!\s)((?:\\.|[^$\\\n])+?)\$(?!\d)/g, (full, prefix, expr) => {
      if (/\s$/.test(expr)) return full;
      if (/^\d+(?:[.,]\d+)?\s+[a-zA-Z]{2,}/.test(expr) && expr.indexOf('\\') < 0) return full;
      const key = `\x00HTML_${tokenBank.length}\x00`;
      tokenBank.push(compileLatexToMathML(expr, false));
      return prefix + key;
    });

    // 3b. Parse Markdown images & links (handles local file:///, Windows paths, balanced parens, Chinese/brackets)
    //     BEFORE escapeHtml and emphasis formatting so underscores/asterisks in filenames never break.
    s = replaceMarkdownLinksAndImages(s, tokenBank, collector);

    // 4. Tokenize safe HTML tags and escape everything else
    s = sanitizeSafeHtmlTokens(s, tokenBank);
    s = escapeHtml(s);

    // 5. Emphasis & strikethrough
    s = s.replace(/\*\*\*([^*]+)\*\*\*/g, '<strong><em>$1</em></strong>');
    s = s.replace(/\*\*([^*]+)\*\*/g, '<strong>$1</strong>');
    s = s.replace(/__([^_]+)__/g, '<strong>$1</strong>');
    s = s.replace(/(^|[^*])\*([^*\n]+)\*(?!\*)/g, '$1<em>$2</em>');
    s = s.replace(/~~([^~]+)~~/g, '<del>$1</del>');

    return s;
  }

  function restoreTokens(html, tokenBank) {
    return html.replace(/\x00HTML_(\d+)\x00/g, (_, idx) => {
      const val = tokenBank[Number(idx)] || '';
      if (val.startsWith('\x00IMG_STANDALONE_') && val.endsWith('\x00')) {
        return val.slice('\x00IMG_STANDALONE_'.length, -1);
      }
      return val;
    });
  }

  function extractDisplayMathTokens(rawText, mathBank) {
    let text = String(rawText || '').replace(/\r\n/g, '\n');
    const inlineCodes = [];
    text = text.replace(/`[^`\n]+`/g, (m) => {
      const k = `\x00ICODE_${inlineCodes.length}\x00`;
      inlineCodes.push(m);
      return k;
    });
    text = text.replace(/\$\$([\s\S]+?)\$\$/g, (_, expr) => {
      const idx = mathBank.length;
      mathBank.push(compileLatexToMathML(expr, true));
      return `\n\x00MATHBLK_${idx}\x00\n`;
    });
    text = text.replace(/\\\[([\s\S]+?)\\\]/g, (_, expr) => {
      const idx = mathBank.length;
      mathBank.push(compileLatexToMathML(expr, true));
      return `\n\x00MATHBLK_${idx}\x00\n`;
    });
    text = text.replace(/\\begin\{(equation\*?|align\*?|aligned|gather\*?|gathered|split|pmatrix|bmatrix|Bmatrix|vmatrix|Vmatrix|matrix|cases|dcases)\}([\s\S]+?)\\end\{\1\}/g, (full) => {
      const idx = mathBank.length;
      mathBank.push(compileLatexToMathML(full, true));
      return `\n\x00MATHBLK_${idx}\x00\n`;
    });
    text = text.replace(/\x00ICODE_(\d+)\x00/g, (_, cIdx) => inlineCodes[Number(cIdx)] || '');
    return text;
  }

  function renderMarkdownBlockSegment(rawSegmentText) {
    const tokenBank = [];
    const mathBank = [];
    const preprocessed = extractDisplayMathTokens(rawSegmentText, mathBank);
    const lines = preprocessed.split('\n');
    const out = [];
    let i = 0;

    function isTableSeparator(ln) {
      return /^\s*\|?(?:\s*:?-{2,}:?\s*\|)+\s*(?::?-{2,}:?\s*\|?)?\s*$/.test(ln);
    }
    function splitTableCells(ln) {
      let t = ln.trim();
      if (t.startsWith('|')) t = t.slice(1);
      if (t.endsWith('|')) t = t.slice(0, -1);
      return t.split('|').map(c => c.trim());
    }

    while (i < lines.length) {
      const line = lines[i];
      const trimmed = line.trim();
      if (!trimmed) { i++; continue; }

      const mathBlkMatch = trimmed.match(/^\x00MATHBLK_(\d+)\x00$/);
      if (mathBlkMatch) { out.push(mathBank[Number(mathBlkMatch[1])] || ''); i++; continue; }

      if (/^(?:-{3,}|\*{3,}|_{3,})$/.test(trimmed)) { out.push('<hr/>'); i++; continue; }

      const hMatch = line.match(/^\s*(#{1,6})\s+(.+?)\s*$/);
      if (hMatch) {
        const lvl = hMatch[1].length;
        out.push(`<h${lvl}>${formatInlineMarkdown(hMatch[2], tokenBank, mathBank)}</h${lvl}>`);
        i++;
        continue;
      }

      if (trimmed.includes('|') && i + 1 < lines.length && isTableSeparator(lines[i + 1])) {
        const headers = splitTableCells(lines[i]);
        const aligns = splitTableCells(lines[i + 1]).map(a => {
          if (a.startsWith(':') && a.endsWith(':')) return 'center';
          if (a.endsWith(':')) return 'right';
          return 'left';
        });
        i += 2;
        let tbl = '<div class="table-wrap"><table><thead><tr>';
        headers.forEach((h, cIdx) => {
          tbl += `<th style="text-align:${aligns[cIdx] || 'left'}">${formatInlineMarkdown(h, tokenBank, mathBank)}</th>`;
        });
        tbl += '</tr></thead><tbody>';
        while (i < lines.length && lines[i].trim().includes('|') && lines[i].trim() !== '') {
          const cells = splitTableCells(lines[i]);
          tbl += '<tr>';
          headers.forEach((_, cIdx) => {
            tbl += `<td style="text-align:${aligns[cIdx] || 'left'}">${formatInlineMarkdown(cells[cIdx] || '', tokenBank, mathBank)}</td>`;
          });
          tbl += '</tr>';
          i++;
        }
        tbl += '</tbody></table></div>';
        out.push(tbl);
        continue;
      }

      if (/^\s*>\s?/.test(line)) {
        const bqLines = [];
        while (i < lines.length && /^\s*>\s?/.test(lines[i])) {
          bqLines.push(lines[i].replace(/^\s*>\s?/, ''));
          i++;
        }
        out.push(`<blockquote>${bqLines.map(l => formatInlineMarkdown(l, tokenBank, mathBank)).join('<br/>')}</blockquote>`);
        continue;
      }

      if (/^\s*[-*+]\s+/.test(line)) {
        const items = [];
        const listImages = { images: [], seen: new Set() };
        while (i < lines.length && /^\s*[-*+]\s+/.test(lines[i])) {
          let itemBody = lines[i].replace(/^\s*[-*+]\s+/, '');
          itemBody = itemBody
            .replace(/^\[x\]\s+/i, '<input type="checkbox" checked disabled style="margin-right:5px;"/>')
            .replace(/^\[\s\]\s+/, '<input type="checkbox" disabled style="margin-right:5px;"/>');
          items.push(`<li>${formatInlineMarkdown(itemBody, tokenBank, mathBank, listImages)}</li>`);
          i++;
        }
        out.push(`<ul>${items.join('')}</ul>`);
        if (listImages.images.length > 0) {
          out.push(buildImageGridHtml(listImages.images));
        }
        continue;
      }

      if (/^\s*\d+\.\s+/.test(line)) {
        const items = [];
        const listImages = { images: [], seen: new Set() };
        while (i < lines.length && /^\s*\d+\.\s+/.test(lines[i])) {
          const numMatch = lines[i].match(/^\s*(\d+)\.\s+(.*)$/);
          const valAttr = numMatch ? ` value="${numMatch[1]}"` : '';
          const itemBody = numMatch ? numMatch[2] : lines[i].replace(/^\s*\d+\.\s+/, '');
          items.push(`<li${valAttr}>${formatInlineMarkdown(itemBody, tokenBank, mathBank, listImages)}</li>`);
          i++;
        }
        out.push(`<ol>${items.join('')}</ol>`);
        if (listImages.images.length > 0) {
          out.push(buildImageGridHtml(listImages.images));
        }
        continue;
      }

      const pLines = [];
      const pImages = { images: [], seen: new Set() };
      while (
        i < lines.length &&
        lines[i].trim() !== '' &&
        !/^\x00MATHBLK_\d+\x00$/.test(lines[i].trim()) &&
        !/^(?:-{3,}|\*{3,}|_{3,})$/.test(lines[i].trim()) &&
        !/^\s*#{1,6}\s+/.test(lines[i]) &&
        !/^\s*>\s?/.test(lines[i]) &&
        !/^\s*[-*+]\s+/.test(lines[i]) &&
        !/^\s*\d+\.\s+/.test(lines[i]) &&
        !(lines[i].trim().includes('|') && i + 1 < lines.length && isTableSeparator(lines[i + 1]))
      ) {
        pLines.push(formatInlineMarkdown(lines[i], tokenBank, mathBank, pImages));
        i++;
      }

      // Separate standalone `![alt](url)` lines into a crisp `.chat-img-grid` in place,
      // while collecting inline `[label](file:///.../img.png)` links into a gallery below `<p>`.
      const hasStandaloneToken = (s) => {
        const tokens = s.match(/\x00HTML_(\d+)\x00/g);
        if (!tokens || tokens.length === 0) return false;
        const remainder = s.replace(/\x00HTML_\d+\x00/g, '').trim();
        if (remainder.length > 0) return false;
        return tokens.every(tk => {
          const idx = Number(tk.replace(/\D/g, ''));
          return String(tokenBank[idx] || '').startsWith('\x00IMG_STANDALONE_');
        });
      };

      const inlineOnlyLines = [];
      const standaloneItems = [];
      const flushInlineLines = () => {
        if (inlineOnlyLines.length > 0) {
          out.push(`<p>${inlineOnlyLines.join('<br/>')}</p>`);
          inlineOnlyLines.length = 0;
        }
      };
      const flushStandaloneCards = () => {
        if (standaloneItems.length > 0) {
          const countAttr = standaloneItems.length === 1 ? '1' : 'multi';
          out.push(`<div class="chat-img-grid" data-count="${countAttr}">${standaloneItems.join('')}</div>`);
          standaloneItems.length = 0;
        }
      };

      pLines.forEach(pl => {
        if (hasStandaloneToken(pl)) {
          flushInlineLines();
          const tks = pl.match(/\x00HTML_(\d+)\x00/g) || [];
          tks.forEach(tk => {
            const idx = Number(tk.replace(/\D/g, ''));
            const val = String(tokenBank[idx] || '');
            if (val.startsWith('\x00IMG_STANDALONE_') && val.endsWith('\x00')) {
              standaloneItems.push(val.slice('\x00IMG_STANDALONE_'.length, -1));
            }
          });
        } else {
          flushStandaloneCards();
          inlineOnlyLines.push(pl);
        }
      });
      flushInlineLines();
      flushStandaloneCards();

      const linkGalleryImages = pImages.images.filter(img => !img.standalone);
      if (linkGalleryImages.length > 0) {
        out.push(buildImageGridHtml(linkGalleryImages));
      }
    }

    return restoreTokens(out.join(''), tokenBank);
  }

  // Only cache complete segments before a fence. The trailing paragraph/table can still change.
  const completedSegments = new Map();
  let segmentEntities;
  function completedSegment(text) {
    const entities = knownEntitiesProvider();
    if (entities !== segmentEntities) {
      completedSegments.clear();
      segmentEntities = entities;
    }
    if (completedSegments.has(text)) return completedSegments.get(text);
    const html = renderMarkdownBlockSegment(text);
    if (text.length <= 8192 && html.length <= 32768) {
      if (completedSegments.size >= 64) completedSegments.delete(completedSegments.keys().next().value);
      completedSegments.set(text, html);
    }
    return html;
  }

  function renderRichContent(md, onChoices) {
    if (!md) return '';
    const src = onChoices ? String(md).replace(/```acp-choices[ \t]*$/i, '$&\n') : String(md);
    const fenceRegex = /```([^\n`]*)\n([\s\S]*?)(?:```|$)/g;
    let html = '';
    let lastIndex = 0;
    let match;

    while ((match = fenceRegex.exec(src)) !== null) {
      if (match.index > lastIndex) {
        html += completedSegment(src.slice(lastIndex, match.index));
      }
      const lang = (match[1] || '').trim() || 'code';
      const codeBody = match[2] || '';
      const langLower = lang.toLowerCase();
      if (onChoices && langLower === 'acp-choices') {
        html += onChoices(codeBody, match[0].endsWith('```'));
      } else if (langLower === 'math' || langLower === 'latex' || langLower === 'katex') {
        html += compileLatexToMathML(codeBody, true);
      } else {
        const encodedForCopy = encodeURIComponent(codeBody);
        html +=
          `<div class="code-wrap">` +
            `<div class="code-bar"><span>${escapeHtml(lang)}</span>` +
            `<button type="button" class="code-copy" data-copy="${encodedForCopy}" aria-label="复制代码">复制</button></div>` +
            `<pre><code>${escapeHtml(codeBody)}</code></pre>` +
          `</div>`;
      }
      lastIndex = fenceRegex.lastIndex;
    }

    if (lastIndex < src.length) {
      html += renderMarkdownBlockSegment(src.slice(lastIndex));
    }
    return html;
  }

  function copyTextSafe(text) {
    const str = String(text || '');
    if (navigator.clipboard && navigator.clipboard.writeText) {
      return navigator.clipboard.writeText(str).catch(() => fallbackExecCopy(str));
    }
    return Promise.resolve(fallbackExecCopy(str));
  }

  function fallbackExecCopy(str) {
    try {
      const ta = document.createElement('textarea');
      ta.value = str;
      ta.setAttribute('readonly', '');
      ta.style.position = 'fixed';
      ta.style.opacity = '0';
      document.body.appendChild(ta);
      ta.select();
      const ok = document.execCommand('copy');
      document.body.removeChild(ta);
      return ok;
    } catch (_) {
      return false;
    }
  }

  global.AcpMarkdown = {
    escapeHtml,
    renderRichContent,
    setKnownEntitiesProvider,
    isLikelySolidWorksEntity,
    copyTextSafe,
    isLocalFileUrl,
    isImageUrl,
    normalizeLocalPath,
    getFilenameFromPath,
    buildImageCardHtml,
    buildImageGridHtml
  };
})(window);

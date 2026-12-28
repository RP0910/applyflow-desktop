// Side panels can be dragged, like the editor and chat panes in Cursor.
// The built screens keep fixed 220px and 440px columns; this script overrides those widths and remembers them.
// The left menu can also collapse to an icon strip so the job browser and screens get more room.
(() => {
  if (window.__afLayout) return;
  window.__afLayout = true;

  const KEY = 'applyflow.layout.v1';
  const MIN_RAIL = 180;
  const MAX_RAIL = 360;
  const COLLAPSED_RAIL = 64;
  const MIN_PANEL = 300;
  const MAX_PANEL = 640;
  const MIN_BROWSER = 480;
  const DEFAULTS = { rail: 220, panel: 440, collapsed: false };

  const read = () => {
    try {
      const saved = JSON.parse(localStorage.getItem(KEY) || 'null');
      return {
        rail: Number(saved?.rail) || DEFAULTS.rail,
        panel: Number(saved?.panel) || DEFAULTS.panel,
        collapsed: saved?.collapsed === true,
      };
    } catch {
      return { ...DEFAULTS };
    }
  };

  const write = (size) => {
    try { localStorage.setItem(KEY, JSON.stringify(size)); } catch { /* private mode */ }
  };

  let size = read();

  const clamp = (value, min, max) => Math.min(max, Math.max(min, value));

  const railWidth = () => (size.collapsed ? COLLAPSED_RAIL : size.rail);

  const limits = () => {
    const width = window.innerWidth;
    const apply = document.querySelector('.apply-view');
    const usedRail = size.collapsed ? COLLAPSED_RAIL : MIN_RAIL;
    const panelMax = apply ? Math.min(MAX_PANEL, width - usedRail - MIN_BROWSER) : MAX_PANEL;
    const railMax = Math.min(MAX_RAIL, width - MIN_BROWSER - (apply ? MIN_PANEL : 0));
    return {
      railMin: MIN_RAIL,
      railMax: Math.max(MIN_RAIL, railMax),
      panelMin: MIN_PANEL,
      panelMax: Math.max(MIN_PANEL, panelMax),
    };
  };

  const applySize = () => {
    const box = limits();
    size = {
      rail: clamp(size.rail, box.railMin, box.railMax),
      panel: clamp(size.panel, box.panelMin, box.panelMax),
      collapsed: !!size.collapsed,
    };
    const root = document.documentElement;
    root.style.setProperty('--af-rail', `${Math.round(railWidth())}px`);
    root.style.setProperty('--af-panel', `${Math.round(size.panel)}px`);
    root.classList.toggle('af-rail-collapsed', size.collapsed);
    syncCollapsedChrome();
  };

  const style = document.createElement('style');
  style.textContent = `
    :root { --af-rail: 220px; --af-panel: 440px; }
    .desktop { grid-template-columns: var(--af-rail) 1fr !important; }
    .apply-view { grid-template-columns: minmax(0, 1fr) var(--af-panel) !important; }
    /* Extra injected pages are more .desktop grid items. Keep them in the content column
       so Settings and the other screens are not pushed under the job browser. */
    .desktop > #af-auto-view,
    .desktop > #af-gpt-view { grid-column: 2; grid-row: 1 / -1; }
    .desktop:not(.view-apply) > .apply-view { display: none !important; }
    .af-split {
      position: absolute; top: 0; bottom: 0; width: 10px; z-index: 20;
      cursor: col-resize; touch-action: none; background: transparent;
    }
    .af-split::after {
      content: ''; position: absolute; top: 0; bottom: 0; left: 4px; width: 2px;
      background: transparent;
    }
    .af-split:hover::after, .af-split.is-dragging::after { background: var(--blue, #007595); }
    .rail {
      position: relative; min-width: 0; overflow-x: hidden !important; overflow-y: auto;
    }
    .rail-item, .rail-find, .rail-claude, .rail-bottom, .rail-foot, .rail-brand {
      min-width: 0; max-width: 100%; box-sizing: border-box;
    }
    .rail-find .hint, .rail-foot { overflow-wrap: anywhere; white-space: normal; }
    .rail-brand .brand-logo { max-width: calc(100% - 34px); }
    .rail-brand {
      display: flex; align-items: center; justify-content: space-between; gap: 6px;
      width: 100%; padding-right: 8px;
    }
    .af-rail-mark { display: none; width: 28px; height: 28px; border-radius: 7px; object-fit: contain; }
    .af-rail-toggle {
      all: unset; box-sizing: border-box; flex: none; position: relative; z-index: 21;
      width: 28px; height: 28px; border-radius: 8px;
      display: inline-grid; place-items: center;
      color: var(--muted, #52525c); cursor: pointer;
    }
    .af-rail-toggle:hover { background: var(--zinc-100, #f4f4f5); color: var(--ink, #18181b); }
    .af-rail-toggle:focus-visible { box-shadow: var(--focus, 0 0 0 3px rgba(0, 117, 149, .3)); }
    .apply-panel { position: relative; }
    .progress-line { align-items: flex-start; }
    .progress-line__text {
      white-space: normal !important;
      overflow: visible !important;
      text-overflow: unset !important;
      overflow-wrap: anywhere;
    }
    /* Keep the handles inside the menu and Apply panel. The job browser is a separate window over the pane,
       so a handle that sticks into that pane cannot be dragged. */
    .af-split-rail { right: 0; }
    .af-split-panel { left: 0; }
    body.af-resizing, body.af-resizing * { cursor: col-resize !important; user-select: none !important; }

    html.af-rail-collapsed .af-split-rail { display: none; }
    html.af-rail-collapsed .rail { padding: 12px 6px 10px; align-items: stretch; }
    html.af-rail-collapsed .rail-brand {
      flex-direction: column; justify-content: center; gap: 8px;
      padding: 2px 0 10px;
    }
    html.af-rail-collapsed .rail-brand .brand-logo { max-width: 100%; }
    html.af-rail-collapsed .rail-brand .brand-logo { display: none; }
    html.af-rail-collapsed .af-rail-mark { display: block; }
    html.af-rail-collapsed .rail-item,
    html.af-rail-collapsed .rail-find,
    html.af-rail-collapsed .rail-claude,
    html.af-rail-collapsed .af-rail-gpt {
      justify-content: center; gap: 0; padding-left: 0; padding-right: 0;
    }
    html.af-rail-collapsed .rail-item,
    html.af-rail-collapsed #af-auto-nav,
    html.af-rail-collapsed #af-gpt-nav {
      font-size: 0; line-height: 0;
    }
    html.af-rail-collapsed .rail-item svg,
    html.af-rail-collapsed #af-auto-nav svg,
    html.af-rail-collapsed #af-gpt-nav svg {
      width: 18px; height: 18px;
    }
    html.af-rail-collapsed .rail-find span,
    html.af-rail-collapsed .rail-claude > span:not(.rail-dot),
    html.af-rail-collapsed .rail-foot,
    html.af-rail-collapsed .af-rail-head,
    html.af-rail-collapsed .af-rail-copy {
      display: none !important;
    }
    html.af-rail-collapsed .rail-find { padding: 10px 0; }
    html.af-rail-collapsed .rail-claude { padding: 8px 0; }
    html.af-rail-collapsed .rail-dot { margin-top: 0; }
    html.af-rail-collapsed #af-gpt-rail { align-items: center; }
    html.af-rail-collapsed .af-rail-gpt { width: 36px; padding: 7px 0; }
    html.af-rail-collapsed #af-auto-nav { position: relative; }
    html.af-rail-collapsed #af-auto-nav .af-count {
      position: absolute; top: 2px; right: 4px; margin: 0;
      min-width: 14px; padding: 0 4px; font-size: 10px; line-height: 14px;
    }
  `;

  const ensureStyle = () => {
    if (!style.isConnected) (document.head || document.documentElement).appendChild(style);
  };

  const labelOf = (el) => (el.getAttribute('aria-label') || el.textContent || '').replace(/\s+/g, ' ').trim();

  const syncCollapsedChrome = () => {
    const rail = document.querySelector('.rail');
    if (!rail) return;
    rail.classList.toggle('af-rail-collapsed', size.collapsed);
    const toggle = rail.querySelector('.af-rail-toggle');
    if (toggle) {
      toggle.setAttribute('aria-expanded', size.collapsed ? 'false' : 'true');
      toggle.setAttribute('aria-label', size.collapsed ? 'Expand menu' : 'Collapse menu');
      toggle.title = size.collapsed ? 'Expand menu (Ctrl+B)' : 'Collapse menu (Ctrl+B)';
      toggle.innerHTML = size.collapsed
        ? '<svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M6 3.5 10.5 8 6 12.5"/><path d="M3 3v10"/></svg>'
        : '<svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M10 3.5 5.5 8 10 12.5"/><path d="M13 3v10"/></svg>';
    }
    const items = rail.querySelectorAll('.rail-item, .rail-find, .rail-claude, .af-rail-gpt');
    for (const el of items) {
      if (size.collapsed) {
        if (!el.dataset.afTitleSaved) {
          el.dataset.afTitleSaved = '1';
          el.dataset.afTitle = el.getAttribute('title') || '';
        }
        const label = labelOf(el);
        if (label) el.setAttribute('title', label);
      } else if (el.dataset.afTitleSaved) {
        const prev = el.dataset.afTitle || '';
        if (prev) el.setAttribute('title', prev);
        else el.removeAttribute('title');
        delete el.dataset.afTitleSaved;
        delete el.dataset.afTitle;
      }
    }
  };

  const setCollapsed = (collapsed) => {
    size = { ...size, collapsed: !!collapsed };
    applySize();
    write(size);
  };

  window.__afToggleRail = () => setCollapsed(!size.collapsed);

  const toggleButton = () => {
    const el = document.createElement('button');
    el.type = 'button';
    el.className = 'af-rail-toggle';
    el.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      setCollapsed(!size.collapsed);
    });
    return el;
  };

  const brandMark = () => {
    const img = document.createElement('img');
    img.className = 'af-rail-mark';
    img.src = './brand/app-icon.png';
    img.alt = '';
    img.width = 28;
    img.height = 28;
    return img;
  };

  const splitter = (kind) => {
    const el = document.createElement('div');
    el.className = `af-split af-split-${kind}`;
    el.setAttribute('role', 'separator');
    el.setAttribute('aria-orientation', 'vertical');
    el.setAttribute('aria-label', kind === 'rail' ? 'Resize menu' : 'Resize apply panel');
    el.tabIndex = 0;
    el.addEventListener('pointerdown', (e) => startDrag(kind, e));
    el.addEventListener('dblclick', () => {
      size = { ...size, [kind]: DEFAULTS[kind], collapsed: kind === 'rail' ? false : size.collapsed };
      applySize();
      write(size);
    });
    el.addEventListener('keydown', (e) => {
      const step = e.shiftKey ? 24 : 8;
      if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight') return;
      e.preventDefault();
      const dir = e.key === 'ArrowRight' ? 1 : -1;
      size = { ...size, [kind]: size[kind] + (kind === 'rail' ? dir : -dir) * step };
      applySize();
      write(size);
    });
    return el;
  };

  const startDrag = (kind, event) => {
    if (event.button !== 0) return;
    if (kind === 'rail' && size.collapsed) return;
    event.preventDefault();
    const handle = event.currentTarget;
    handle.classList.add('is-dragging');
    document.body.classList.add('af-resizing');
    handle.setPointerCapture(event.pointerId);
    const startX = event.clientX;
    const start = { ...size };
    const move = (e) => {
      const dx = e.clientX - startX;
      size = kind === 'rail'
        ? { ...start, rail: start.rail + dx }
        : { ...start, panel: start.panel - dx };
      applySize();
    };
    const stop = () => {
      handle.classList.remove('is-dragging');
      document.body.classList.remove('af-resizing');
      handle.removeEventListener('pointermove', move);
      handle.removeEventListener('pointerup', stop);
      handle.removeEventListener('pointercancel', stop);
      write(size);
    };
    handle.addEventListener('pointermove', move);
    handle.addEventListener('pointerup', stop);
    handle.addEventListener('pointercancel', stop);
  };

  const mount = () => {
    ensureStyle();
    const rail = document.querySelector('.rail');
    if (rail) {
      const brand = rail.querySelector('.rail-brand');
      if (brand && !brand.querySelector('.af-rail-mark')) brand.appendChild(brandMark());
      if (brand && !brand.querySelector('.af-rail-toggle')) brand.appendChild(toggleButton());
      if (!rail.querySelector('.af-split-rail')) rail.appendChild(splitter('rail'));
    }
    const panel = document.querySelector('.apply-panel');
    if (panel && !panel.querySelector('.af-split-panel')) panel.appendChild(splitter('panel'));
    applySize();
  };

  const onKey = (e) => {
    if (!(e.ctrlKey || e.metaKey) || e.altKey || e.shiftKey) return;
    if (e.key !== 'b' && e.key !== 'B') return;
    const tag = (e.target && e.target.tagName) || '';
    if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT' || e.target?.isContentEditable) return;
    e.preventDefault();
    setCollapsed(!size.collapsed);
  };

  const start = () => {
    mount();
    new MutationObserver(mount).observe(document.documentElement, { childList: true, subtree: true });
    window.addEventListener('resize', applySize);
    window.addEventListener('keydown', onKey);
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start, { once: true });
  else start();
})();

// Side panels can be dragged, like the editor and chat panes in Cursor.
// The built screens keep fixed 220px and 440px columns; this script overrides those widths and remembers them.
(() => {
  if (window.__afLayout) return;
  window.__afLayout = true;

  const KEY = 'applyflow.layout.v1';
  const MIN_RAIL = 180;
  const MAX_RAIL = 360;
  const MIN_PANEL = 300;
  const MAX_PANEL = 640;
  const MIN_BROWSER = 480;
  const DEFAULTS = { rail: 220, panel: 440 };

  const read = () => {
    try {
      const saved = JSON.parse(localStorage.getItem(KEY) || 'null');
      return {
        rail: Number(saved?.rail) || DEFAULTS.rail,
        panel: Number(saved?.panel) || DEFAULTS.panel,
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

  const limits = () => {
    const width = window.innerWidth;
    const apply = document.querySelector('.apply-view');
    const panelMax = apply ? Math.min(MAX_PANEL, width - MIN_RAIL - MIN_BROWSER) : MAX_PANEL;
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
    };
    const root = document.documentElement;
    root.style.setProperty('--af-rail', `${Math.round(size.rail)}px`);
    root.style.setProperty('--af-panel', `${Math.round(size.panel)}px`);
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
    .rail-brand .brand-logo { max-width: 100%; }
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
  `;

  const ensureStyle = () => {
    if (!style.isConnected) (document.head || document.documentElement).appendChild(style);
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
      size = { ...size, [kind]: DEFAULTS[kind] };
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
    applySize();
    const rail = document.querySelector('.rail');
    if (rail && !rail.querySelector('.af-split-rail')) rail.appendChild(splitter('rail'));
    const panel = document.querySelector('.apply-panel');
    if (panel && !panel.querySelector('.af-split-panel')) panel.appendChild(splitter('panel'));
  };

  const start = () => {
    mount();
    new MutationObserver(mount).observe(document.documentElement, { childList: true, subtree: true });
    window.addEventListener('resize', applySize);
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start, { once: true });
  else start();
})();

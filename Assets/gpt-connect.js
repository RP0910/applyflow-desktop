// Connect several GPT chats and let ApplyFlow share resume work across them.
(() => {
  if (window.__afGptConnect) return;
  window.__afGptConnect = true;

  const VIEW_ID = 'af-gpt-view';
  const NAV_ID = 'af-gpt-nav';
  const RAIL_ID = 'af-gpt-status';
  const SETTINGS_ID = 'af-settings-gpts';
  let pool = null;
  let open = false;
  let mounting = false;
  let scheduled = false;
  let observer = null;
  let busy = '';
  let appVersion = '';
  let eligibleRetryAt = 0;
  let eligibleRetryUrl = '';
  let activeProvider = '';

  const invoke = (method, ...args) => window.applyflow?.invoke(method, ...args);

  const style = document.createElement('style');
  style.textContent = `
    #${VIEW_ID} {
      display: none; height: 100vh; min-width: 0; overflow: auto;
      background: var(--panel, #f6f7f8); padding: 28px 32px 40px;
      grid-column: 2; grid-row: 1 / -1;
    }
    .desktop.af-gpt-open > .apply-view,
    .desktop.af-gpt-open > :not(.rail):not(#${VIEW_ID}) { display: none !important; }
    .desktop.af-gpt-open > #${VIEW_ID} { display: block; }
    #${VIEW_ID} h1 { margin: 0 0 6px; font-size: 22px; }
    #${VIEW_ID} .af-lede { margin: 0 0 18px; color: var(--ink-2, #52606d); max-width: 720px; }
    #${VIEW_ID} .af-row { display: flex; gap: 8px; flex-wrap: wrap; margin-bottom: 16px; align-items: center; }
    #${VIEW_ID} .af-card {
      background: var(--surface, #fff); border: 1px solid var(--border, #e4e7eb);
      border-radius: 12px; padding: 14px 16px; margin-bottom: 10px;
    }
    #${VIEW_ID} .af-card h2 { margin: 0 0 4px; font-size: 15px; }
    #${VIEW_ID} .af-tabs {
      display: flex; gap: 8px; flex-wrap: wrap; margin: 4px 0 14px;
    }
    #${VIEW_ID} .af-tab {
      display: inline-flex; align-items: center; gap: 8px;
      border: 1px solid var(--border, #e4e7eb); background: var(--surface, #fff);
      color: var(--ink-2, #52606d); border-radius: 999px; padding: 7px 12px;
      font-size: 13px; font-weight: 600; cursor: pointer;
    }
    #${VIEW_ID} .af-tab:hover { border-color: #9fb3c8; color: var(--ink, #1f2933); }
    #${VIEW_ID} .af-tab[aria-selected="true"] {
      background: #0f5f75; border-color: #0f5f75; color: #fff;
    }
    #${VIEW_ID} .af-tab[aria-selected="true"] .af-dot { box-shadow: 0 0 0 2px rgba(255,255,255,.35); }
    #${VIEW_ID} .af-tab .af-count { font-weight: 500; opacity: .85; font-size: 12px; }
    #${VIEW_ID} .af-panel {
      background: var(--surface, #fff); border: 1px solid var(--border, #e4e7eb);
      border-radius: 14px; padding: 16px 16px 8px; margin-bottom: 16px;
    }
    #${VIEW_ID} .af-panel-head {
      display: flex; justify-content: space-between; gap: 12px; align-items: flex-start;
      flex-wrap: wrap; margin-bottom: 12px;
    }
    #${VIEW_ID} .af-panel-head h2 { margin: 0 0 4px; font-size: 18px; }
    #${VIEW_ID} .af-account {
      border: 1px solid var(--border, #e4e7eb); border-radius: 12px;
      padding: 12px 14px; margin-bottom: 10px; background: var(--panel, #f8fafb);
    }
    #${VIEW_ID} .af-account h3 { margin: 0 0 4px; font-size: 14px; }
    #${VIEW_ID} .af-order {
      background: var(--surface, #fff); border: 1px solid var(--border, #e4e7eb);
      border-radius: 14px; padding: 14px 16px; margin-bottom: 12px;
    }
    #${VIEW_ID} .af-order h2 { margin: 0 0 6px; font-size: 15px; }
    #${VIEW_ID} .af-order-row {
      display: flex; align-items: center; gap: 8px; flex-wrap: wrap;
      padding: 8px 0; border-top: 1px solid var(--border, #e4e7eb);
    }
    #${VIEW_ID} .af-order-row:first-of-type { border-top: 0; }
    #${VIEW_ID} .af-order-name { flex: 1 1 180px; min-width: 0; font-size: 13px; font-weight: 600; }
    #${VIEW_ID} .af-meta { color: var(--ink-2, #52606d); font-size: 12px; margin-bottom: 6px; }
    #${VIEW_ID} .af-reason { margin: 0 0 10px; }
    #${VIEW_ID} .af-toggle { display: flex; gap: 8px; align-items: flex-start; margin: 0 0 16px; }
    #${VIEW_ID} .af-dot, #${RAIL_ID} .af-dot, #${SETTINGS_ID} .af-dot {
      display: inline-block; width: 8px; height: 8px; border-radius: 50%; margin-right: 6px;
      background: #c2410c; vertical-align: middle; flex: 0 0 auto;
    }
    #${VIEW_ID} .af-dot.ready, #${RAIL_ID} .af-dot.ready, #${SETTINGS_ID} .af-dot.ready { background: #15803d; }
    #${VIEW_ID} .af-dot.wait, #${RAIL_ID} .af-dot.wait, #${SETTINGS_ID} .af-dot.wait { background: #ca8a04; }
    #${VIEW_ID} .af-dot.limited, #${RAIL_ID} .af-dot.limited, #${SETTINGS_ID} .af-dot.limited { background: #b45309; }
    .rail-bottom > .rail-claude { display: none !important; }
    #${RAIL_ID} {
      display: flex; flex-direction: column; gap: 1px; min-width: 0; max-width: 100%;
      overflow-x: hidden;
    }
    #${RAIL_ID} .af-rail-head {
      display: flex; align-items: center; justify-content: space-between; gap: 6px;
      padding: 2px 8px 4px; color: var(--muted, #6b7280); font-size: 11px; font-weight: 600;
    }
    #${RAIL_ID} .af-rail-head button {
      all: unset; cursor: pointer; color: var(--blue-strong, #0f5f75); font-size: 11px; font-weight: 600;
    }
    #${RAIL_ID} .af-rail-gpt {
      all: unset; display: flex; align-items: center; gap: 8px; width: 100%; min-width: 0;
      box-sizing: border-box; padding: 5px 8px; border-radius: var(--radius-sm, 8px);
      cursor: pointer; color: var(--ink-2, #52606d); font-size: 12.5px; font-weight: 600;
    }
    #${RAIL_ID} .af-rail-gpt:hover { background: var(--zinc-100, #f4f4f5); color: var(--ink, #1f2933); }
    #${RAIL_ID} .af-rail-gpt span.af-rail-copy { min-width: 0; overflow: hidden; }
    #${RAIL_ID} .af-rail-gpt .af-rail-name,
    #${RAIL_ID} .af-rail-gpt .hint {
      display: block; overflow: hidden; text-overflow: ellipsis; white-space: nowrap;
    }
    #${RAIL_ID} .af-rail-gpt .hint { font-weight: 400; font-size: 11px; color: var(--muted, #6b7280); }
    #${SETTINGS_ID} { margin-top: 8px; }
    #${SETTINGS_ID} .af-settings-list { display: flex; flex-direction: column; gap: 6px; margin: 10px 0; }
    #${SETTINGS_ID} .af-settings-item { display: flex; align-items: center; gap: 8px; font-size: 13px; }
    .af-pool-on [role="radiogroup"][aria-labelledby="set-method-label"] { display: none !important; }
    .af-pool-on [data-af-hide-method-banner="1"] { display: none !important; }
  `;

  const ensureStyle = () => {
    if (!style.isConnected) (document.head || document.documentElement).appendChild(style);
  };

  const escapeHtml = (value) => String(value ?? '').replace(/[&<>"']/g, (ch) => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
  }[ch]));

  const providers = () => pool?.providers || [];
  const catalog = () => pool?.catalog || [];
  const poolOn = () => pool?.usePool !== false;
  const balanceOn = () => pool?.balance !== false;
  const providerOf = (item) => item?.provider || item?.id || '';

  const groups = () => {
    const items = providers();
    const cat = catalog();
    const ids = cat.length ? cat.map((entry) => entry.id) : [...new Set(items.map(providerOf))];
    return ids.map((id) => {
      const meta = cat.find((entry) => entry.id === id) || { id, label: items.find((item) => providerOf(item) === id)?.label || id, canAdd: true };
      const accounts = items.filter((item) => providerOf(item) === id);
      const ready = accounts.filter((item) => item.state === 'ready' && item.enabled !== false).length;
      const enabled = accounts.filter((item) => item.enabled !== false).length;
      return { ...meta, accounts, ready, enabled };
    });
  };

  const currentGroup = () => {
    const all = groups();
    if (!all.some((group) => group.id === activeProvider)) activeProvider = all[0]?.id || '';
    return all.find((group) => group.id === activeProvider) || all[0] || { id: '', label: '', accounts: [], canAdd: false };
  };

  const groupTone = (group) => {
    if (group.accounts.some((item) => item.state === 'ready')) return 'ready';
    if (group.accounts.some((item) => item.state === 'checking' || item.state === 'connecting')) return 'wait';
    if (group.accounts.some((item) => item.limited || item.state === 'limited')) return 'limited';
    return '';
  };

  const accountTitle = (item) => item.extra ? `Account ${item.slot || ''}`.trim() : 'Account 1';

  const tone = (state) => {
    if (state === 'ready') return 'ready';
    if (state === 'checking' || state === 'connecting') return 'wait';
    if (state === 'limited') return 'limited';
    return '';
  };

  const stateLabel = (item) => {
    if (item.limited || item.state === 'limited') return 'Usage limit';
    if (item.state === 'ready') return 'Connected';
    if (item.state === 'checking') return 'Checking…';
    if (item.state === 'connecting') return 'Connecting…';
    if (item.state === 'signed_out') return 'Not connected';
    return 'Needs attention';
  };

  const syncPoolFlag = () => {
    window.__afGptPoolOn = poolOn();
  };

  const render = () => {
    const view = document.getElementById(VIEW_ID);
    if (!view) return;
    mounting = true;
    try {
      const usePool = poolOn();
      const balance = balanceOn();
      const allGroups = groups();
      const group = currentGroup();
      view.innerHTML = `
        <h1>GPTs</h1>
        <p class="af-lede">Choose a GPT tab, then connect one or more accounts for that service. Each account keeps its own browser profile on this computer. If one account hits a message limit, ApplyFlow can move the job to another connected account.</p>
        <label class="af-toggle">
          <input type="checkbox" data-af="pool" ${usePool ? 'checked' : ''} />
          <span><strong>Use connected GPTs for generation</strong><br /><span class="af-meta">When this is on, ApplyFlow writes with the accounts connected on this page.</span></span>
        </label>
        <label class="af-toggle">
          <input type="checkbox" data-af="balance" ${balance ? 'checked' : ''} ${usePool ? '' : 'disabled'} />
          <span><strong>Balance usage across GPT accounts</strong><br /><span class="af-meta">New jobs can start on the connected account with the fewest finished jobs. With this off, ApplyFlow uses the generation order at the bottom of this page.</span></span>
        </label>
        <div class="af-tabs" role="tablist" aria-label="GPT services">
          ${allGroups.map((entry) => `
            <button type="button" class="af-tab" role="tab" data-af="tab" data-id="${escapeHtml(entry.id)}" aria-selected="${entry.id === group.id ? 'true' : 'false'}">
              <span class="af-dot ${groupTone(entry)}"></span>
              <span>${escapeHtml(entry.label)}</span>
              <span class="af-count">${entry.ready}/${entry.accounts.length || 0}</span>
            </button>
          `).join('')}
        </div>
        <div class="af-panel" role="tabpanel">
          <div class="af-panel-head">
            <div>
              <h2>${escapeHtml(group.label || 'GPT')}</h2>
              <div class="af-meta">${group.ready} of ${group.accounts.length || 0} account${(group.accounts.length || 0) === 1 ? '' : 's'} connected. Add another account if this GPT hits a usage limit.</div>
            </div>
            <button type="button" class="btn btn-primary" data-af="add" data-id="${escapeHtml(group.id)}" ${group.canAdd === false ? 'disabled' : ''}>Add another ${escapeHtml(group.label || 'GPT')} account</button>
          </div>
          ${group.accounts.map((item) => `
            <div class="af-account">
              <h3><span class="af-dot ${tone(item.state)}"></span>${escapeHtml(accountTitle(item))}${item.next && balance ? ' · next' : ''}</h3>
              <div class="af-meta">${escapeHtml(stateLabel(item))} · ${Number(item.uses) || 0} job${(Number(item.uses) || 0) === 1 ? '' : 's'}${item.enabled === false ? ' · off' : ''}</div>
              <p class="af-reason">${escapeHtml(item.detail || '')}</p>
              <div class="af-row">
                <label><input type="checkbox" data-af="enable" data-id="${escapeHtml(item.id)}" ${item.enabled ? 'checked' : ''} /> Use this account</label>
                <button type="button" class="btn btn-primary" data-af="connect" data-id="${escapeHtml(item.id)}">${item.state === 'ready' ? 'Open' : 'Connect'}</button>
                <button type="button" class="btn" data-af="signout" data-id="${escapeHtml(item.id)}">Sign out</button>
                ${item.extra ? `<button type="button" class="btn" data-af="remove" data-id="${escapeHtml(item.id)}">Remove account</button>` : ''}
              </div>
            </div>
          `).join('') || `<p class="af-meta">No accounts yet for this GPT.</p>`}
        </div>
        <div class="af-order">
          <h2>Generation order</h2>
          <p class="af-meta">${balance ? 'Balancing is on, so this order is only a tie-breaker. Turn balancing off to try accounts in this order.' : 'ApplyFlow tries enabled accounts in this order and moves on after a limit or failure.'}</p>
          ${providers().map((item, index) => `
            <div class="af-order-row">
              <span class="af-dot ${tone(item.state)}"></span>
              <span class="af-order-name">${index + 1}. ${escapeHtml(item.label)}${item.enabled === false ? ' · off' : ''}${item.next && balance ? ' · next' : ''}</span>
              <button type="button" class="btn" data-af="up" data-id="${escapeHtml(item.id)}" ${index === 0 ? 'disabled' : ''}>Move up</button>
              <button type="button" class="btn" data-af="down" data-id="${escapeHtml(item.id)}" ${index === providers().length - 1 ? 'disabled' : ''}>Move down</button>
            </div>
          `).join('')}
        </div>
        ${busy ? `<p class="af-meta">${escapeHtml(busy)}</p>` : ''}
      `;
    } finally {
      mounting = false;
    }
  };

  const setOpen = (next) => {
    open = next;
    const desktop = document.querySelector('.desktop');
    desktop?.classList.toggle('af-gpt-open', open);
    const nav = document.getElementById(NAV_ID);
    if (nav) {
      if (open) nav.setAttribute('aria-current', 'page');
      else nav.removeAttribute('aria-current');
    }
    if (open) {
      window.dispatchEvent(new CustomEvent('af-overlay', { detail: 'gpts' }));
      document.querySelectorAll('.rail-item[aria-current="page"]').forEach((el) => {
        if (el.id !== NAV_ID) el.removeAttribute('aria-current');
      });
      render();
      invoke('dice.setVisible', false);
    } else {
      restoreBrowserPane();
    }
  };

  const applyPageActive = () => {
    const desktop = document.querySelector('.desktop');
    return !!desktop
      && desktop.classList.contains('view-apply')
      && !desktop.classList.contains('af-gpt-open')
      && !desktop.classList.contains('af-auto-open');
  };

  const restoreBrowserPane = () => {
    const place = () => {
      if (open) return;
      const show = applyPageActive();
      invoke('dice.setVisible', show);
      if (show) window.dispatchEvent(new Event('resize'));
    };
    requestAnimationFrame(() => {
      place();
      setTimeout(place, 80);
      setTimeout(place, 250);
    });
  };

  const refresh = async () => {
    try {
      pool = await invoke('gptPool.status');
      syncPoolFlag();
      if (open) render();
      updateRail();
      updateSettings();
      rewriteProductCopy();
      updateVersion();
      retryEligibleScan();
    } catch {
      /* screens or bridge are still starting */
    }
  };

  const save = async (patch) => {
    pool = await invoke('gptPool.save', patch);
    syncPoolFlag();
    render();
    updateRail();
    updateSettings();
  };

  const move = async (id, dir) => {
    const order = (pool?.order || providers().map((p) => p.id)).slice();
    const i = order.indexOf(id);
    const j = i + dir;
    if (i < 0 || j < 0 || j >= order.length) return;
    [order[i], order[j]] = [order[j], order[i]];
    await save({ order });
  };

  const mountNav = () => {
    const rail = document.querySelector('.rail');
    if (!rail || document.getElementById(NAV_ID)) return;
    const settings = [...rail.querySelectorAll('.rail-item')].find((el) => (el.textContent || '').trim() === 'Settings');
    const button = document.createElement('button');
    button.type = 'button';
    button.id = NAV_ID;
    button.className = 'rail-item';
    button.innerHTML = `<svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="8" cy="8" r="5.5"></circle><path d="M8 5v3l2 1.5"></path></svg> GPTs`;
    button.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      setOpen(true);
      refresh();
    });
    if (settings) rail.insertBefore(button, settings);
    else rail.appendChild(button);
  };

  const updateRail = () => {
    const rail = document.querySelector('.rail');
    const bottom = rail?.querySelector('.rail-bottom');
    if (!bottom) return;
    let panel = document.getElementById(RAIL_ID);
    if (!panel) {
      panel = document.createElement('div');
      panel.id = RAIL_ID;
      const foot = bottom.querySelector('.rail-foot');
      if (foot) bottom.insertBefore(panel, foot);
      else bottom.appendChild(panel);
    }
    const items = providers().filter((item) => item.enabled !== false);
    const ready = items.filter((item) => item.state === 'ready').length;
    const next = items.find((item) => item.next);
    const railGroups = groups()
      .map((group) => ({ ...group, accounts: group.accounts.filter((item) => item.enabled !== false) }))
      .filter((group) => group.accounts.length);
    panel.innerHTML = `
      <div class="af-rail-head">
        <span>${ready}/${items.length || 0} accounts ready${next && balanceOn() ? ` · next ${escapeHtml(next.label)}` : ''}</span>
        <button type="button" data-af-rail="manage">Manage</button>
      </div>
      ${railGroups.map((group) => `
        ${group.accounts.map((item) => `
          <button type="button" class="af-rail-gpt" data-af-rail="open" data-id="${escapeHtml(item.id)}" title="${escapeHtml(item.detail || item.label)}">
            <span class="af-dot ${tone(item.state)}" aria-hidden="true"></span>
            <span class="af-rail-copy">
              <span class="af-rail-name">${escapeHtml(group.accounts.length > 1 ? item.label : group.label)}${item.next && balanceOn() ? ' · next' : ''}</span>
              <span class="hint">${escapeHtml(stateLabel(item))} · ${Number(item.uses) || 0} job${(Number(item.uses) || 0) === 1 ? '' : 's'}</span>
            </span>
          </button>
        `).join('')}
      `).join('')}
    `;
  };

  const methodRadios = () => [...document.querySelectorAll('input[name="resume-method"]')];

  const currentMethod = () => {
    const checked = methodRadios().find((el) => el.checked);
    if (!checked) return '';
    const label = (checked.closest('label')?.textContent || '').trim();
    if (label.startsWith('Claude API')) return 'api';
    if (label.startsWith('DeepSeek')) return 'deepseek';
    if (label.startsWith('Claude.ai')) return 'chat';
    return '';
  };

  const clickMethod = (kind) => {
    const radio = methodRadios().find((el) => {
      const label = (el.closest('label')?.textContent || '').trim();
      if (kind === 'api') return label.startsWith('Claude API');
      if (kind === 'chat') return label.startsWith('Claude.ai');
      return false;
    });
    radio?.click();
  };

  const updateSettings = () => {
    const heading = document.getElementById('set-ai');
    const section = heading?.closest('section');
    rewriteProductCopy();
    if (!section) {
      document.getElementById(SETTINGS_ID)?.remove();
      return;
    }
    if (heading && /Claude resume generation/.test(heading.textContent || '')) {
      heading.childNodes.forEach((node) => {
        if (node.nodeType === Node.TEXT_NODE && /Claude resume generation/.test(node.textContent || '')) {
          node.textContent = ' Resume generation';
        }
      });
    }
    const engine = section.querySelector('#set-engine')?.closest('label');
    if (engine) {
      engine.childNodes.forEach((node) => {
        if (node.nodeType === Node.TEXT_NODE && /Write documents with Claude/.test(node.textContent || '')) {
          node.textContent = 'Write documents with AI';
        }
      });
    }
    [...section.querySelectorAll('.hint')].forEach((el) => {
      if (/Claude is required for resume generation/.test(el.textContent || '')) {
        el.textContent = 'A connected GPT chat or the Claude API is required for resume generation. PDF rendering and scoring run on this device. API errors are shown without silently substituting employer-only content.';
      }
    });
    const group = section.querySelector('[role="radiogroup"][aria-labelledby="set-method-label"]');
    const field = group?.closest('.field') || group?.parentElement;
    const usePool = poolOn();
    const method = currentMethod();
    const chatMethod = method === 'chat' || method === 'deepseek';
    section.classList.toggle('af-pool-on', usePool);
    [...section.querySelectorAll('.banner')].forEach((el) => {
      const text = el.textContent || '';
      if (/Sign in once|DeepSeek Chat indicator|Claude.ai Chat/i.test(text) && /CAPTCHA|sign-in check|sidebar/i.test(text)) {
        el.setAttribute('data-af-hide-method-banner', usePool && chatMethod ? '1' : '0');
      }
    });
    // The compiled Settings banners are info notes right after the method radios.
    let sibling = field?.nextElementSibling;
    while (sibling && sibling.id !== SETTINGS_ID) {
      const text = sibling.textContent || '';
      if (/Sign in once|DeepSeek Chat|Claude.ai Chat/i.test(text) && sibling.querySelector('strong, .banner-title, h3, p')) {
        sibling.setAttribute('data-af-hide-method-banner', usePool && chatMethod ? '1' : '0');
      }
      sibling = sibling.nextElementSibling;
      if (sibling && sibling.matches('label, .field, h2, h3')) break;
    }
    let panel = document.getElementById(SETTINGS_ID);
    if (!usePool) {
      panel?.remove();
      return;
    }
    if (!panel) {
      panel = document.createElement('div');
      panel.id = SETTINGS_ID;
    }
    if (field && panel.previousElementSibling !== field) field.after(panel);
    else if (!panel.isConnected) section.appendChild(panel);
    const items = providers();
    panel.innerHTML = `
      <div class="stack-sm" role="radiogroup" aria-label="Resume generation method">
        <label class="check">
          <input type="radio" name="af-resume-method" data-af-settings="api" ${method === 'api' ? 'checked' : ''} />
          <span>Claude API<span class="hint" style="display:block">Send resume requests to api.anthropic.com with your API key.</span></span>
        </label>
        <label class="check">
          <input type="radio" name="af-resume-method" data-af-settings="pool" ${chatMethod ? 'checked' : ''} />
          <span>Connected GPT chats<span class="hint" style="display:block">Write with the GPT accounts connected on the GPTs page. Usage is shared across those accounts.</span></span>
        </label>
      </div>
      ${chatMethod ? `
        <p class="hint">${balanceOn()
          ? 'New jobs can start on the enabled GPT with the fewest finished jobs. A job keeps the GPT that already wrote its reply. Open the GPTs page to connect, reorder, or turn one off.'
          : 'Generation uses every enabled GPT below, in try order. Open the GPTs page to connect, reorder, or turn one off.'}</p>
        <div class="af-settings-list">
          ${items.map((item, index) => `
            <div class="af-settings-item">
              <span class="af-dot ${tone(item.state)}"></span>
              <span>${index + 1}. ${escapeHtml(item.label)} · ${escapeHtml(stateLabel(item))} · ${Number(item.uses) || 0} job${(Number(item.uses) || 0) === 1 ? '' : 's'}${item.next && balanceOn() ? ' · next' : ''}${item.enabled === false ? ' · off' : ''}</span>
            </div>
          `).join('')}
        </div>
        <button type="button" class="btn btn-sm" data-af-settings="open-gpts">Open GPTs page</button>
      ` : ''}
    `;
  };

  const retryEligibleScan = () => {
    if (!applyPageActive()) return;
    const text = document.body?.innerText || '';
    if (!/Jobright list: 0 with Apply buttons · 0 ELIGIBLE/.test(text)) return;
    const url = document.querySelector('.apply-view input, .browser-url, input[value*="jobright"]')?.value || location.href;
    if (eligibleRetryUrl === url && Date.now() - eligibleRetryAt < 8000) return;
    const button = [...document.querySelectorAll('button')].find((el) => /Check this page again/i.test(el.textContent || ''));
    if (!button) return;
    eligibleRetryUrl = url;
    eligibleRetryAt = Date.now();
    button.click();
  };

  const rewriteProductCopy = () => {
    const replacements = [
      ['Never sent to Claude.', 'Never sent to a GPT.'],
      ['If you use Claude.ai Chat, that sign-in stays in its own browser profile on this computer. ApplyFlow does not receive your Claude password.',
        'Connected GPT chats keep their sign-in in their own browser profiles on this computer. ApplyFlow does not receive those passwords.'],
      ['What is sent to Claude', 'What is sent to a GPT'],
      ['With Claude.ai Chat, the same resume prompt is typed into a claude.ai conversation in your signed-in session. Each job uses its own chat, titled with the company and role.',
        'With connected GPT chats, the same resume prompt is typed into the signed-in chat ApplyFlow is using. Balancing chooses which GPT starts a job, and that job stays with the same GPT. If one GPT hits a usage limit or cannot finish, ApplyFlow tries another connected GPT. Each job uses its own chat, titled with the company and role.'],
      ['Claude returns text only (JSON). The PDF is drawn on this computer by ApplyFlow’s renderer.',
        'The GPT returns text only (JSON). The PDF is drawn on this computer by ApplyFlow’s renderer.'],
      ['Touch CAPTCHAs, MFA or other multi-factor challenges, including a Claude.ai sign-in check. You sign in to Claude.ai yourself from the sidebar indicator.',
        'Touch CAPTCHAs, MFA or other multi-factor challenges, including a GPT sign-in check. You sign in to each GPT yourself from the GPTs page.'],
    ];
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    const nodes = [];
    while (walker.nextNode()) nodes.push(walker.currentNode);
    for (const node of nodes) {
      let text = node.textContent || '';
      let next = text;
      for (const [from, to] of replacements) next = next.split(from).join(to);
      if (next !== text) node.textContent = next;
    }
    const privacyRow = [...document.querySelectorAll('button')].find((el) => (el.textContent || '').trim() === 'Sign out of DeepSeek Chat')?.parentElement;
    if (privacyRow) {
      const wanted = providers().filter((item) => item.id !== 'claude' && item.id !== 'deepseek');
      const existing = new Set([...privacyRow.querySelectorAll('[data-af-privacy-gpt]')].map((el) => el.getAttribute('data-af-privacy-gpt')));
      for (const item of wanted) {
        if (existing.has(item.id)) continue;
        const button = document.createElement('button');
        button.type = 'button';
        button.className = 'btn btn-sm btn-danger';
        button.dataset.afPrivacyGpt = item.id;
        button.textContent = `Sign out of ${item.label}`;
        button.addEventListener('click', async () => {
          await invoke('gptPool.signOut', item.id);
          refresh();
        });
        privacyRow.appendChild(button);
      }
      [...privacyRow.querySelectorAll('[data-af-privacy-gpt]')].forEach((el) => {
        if (!wanted.some((item) => item.id === el.getAttribute('data-af-privacy-gpt'))) el.remove();
      });
    }
  };

  const updateVersion = async () => {
    if (!appVersion) {
      try {
        const info = await invoke('app.info');
        appVersion = info?.version || '';
      } catch {
        return;
      }
    }
    const foot = document.querySelector('.rail-foot');
    if (foot && appVersion) foot.textContent = `Version ${appVersion}. Not affiliated with Dice or Jobright.`;
  };

  const mountView = () => {
    const desktop = document.querySelector('.desktop');
    if (!desktop || document.getElementById(VIEW_ID)) return;
    const view = document.createElement('section');
    view.id = VIEW_ID;
    view.addEventListener('click', async (e) => {
      const target = e.target.closest('[data-af]');
      if (!target) return;
      const action = target.getAttribute('data-af');
      const id = target.getAttribute('data-id');
      if (action === 'tab' && id) {
        activeProvider = id;
        render();
        return;
      }
      if (action === 'connect' && id) {
        busy = `Opening ${id}…`;
        render();
        await invoke('gptPool.open', id);
        busy = '';
        await refresh();
      }
      if (action === 'signout' && id) {
        busy = `Signing out of ${id}…`;
        render();
        await invoke('gptPool.signOut', id);
        busy = '';
        await refresh();
      }
      if (action === 'add' && id) {
        activeProvider = id;
        busy = `Adding another ${id} account…`;
        render();
        try { pool = await invoke('gptPool.addAccount', id); }
        catch (e) { busy = e?.message || 'Could not add that account.'; render(); return; }
        busy = '';
        await refresh();
      }
      if (action === 'remove' && id) {
        busy = `Removing ${id}…`;
        render();
        try { pool = await invoke('gptPool.removeAccount', id); }
        catch (e) { busy = e?.message || 'Could not remove that account.'; render(); return; }
        busy = '';
        await refresh();
      }
      if (action === 'up' && id) await move(id, -1);
      if (action === 'down' && id) await move(id, 1);
    });
    view.addEventListener('change', async (e) => {
      const target = e.target.closest('[data-af]');
      if (!target) return;
      const action = target.getAttribute('data-af');
      if (action === 'pool') await save({ usePool: target.checked });
      if (action === 'balance') await save({ balance: target.checked });
      if (action === 'enable') {
        const enabled = {};
        for (const item of providers()) enabled[item.id] = item.id === target.getAttribute('data-id') ? target.checked : item.enabled;
        await save({ enabled });
      }
    });
    desktop.appendChild(view);
  };

  const mount = () => {
    if (mounting) return;
    mounting = true;
    observer?.disconnect();
    try {
      ensureStyle();
      mountNav();
      mountView();
      updateRail();
      updateSettings();
      rewriteProductCopy();
      updateVersion();
      retryEligibleScan();
      const desktop = document.querySelector('.desktop');
      if (desktop) desktop.classList.toggle('af-gpt-open', open);
      if (open) document.getElementById(NAV_ID)?.setAttribute('aria-current', 'page');
    } finally {
      mounting = false;
      observer?.observe(document.documentElement, { childList: true, subtree: true });
    }
  };

  const scheduleMount = () => {
    if (mounting || scheduled) return;
    scheduled = true;
    requestAnimationFrame(() => {
      scheduled = false;
      mount();
    });
  };

  const start = () => {
    observer = new MutationObserver(scheduleMount);
    mount();
    document.addEventListener('click', (e) => {
      const railAction = e.target.closest?.('[data-af-rail]');
      if (railAction) {
        e.preventDefault();
        const action = railAction.getAttribute('data-af-rail');
        if (action === 'manage') {
          setOpen(true);
          refresh();
        }
        if (action === 'open') invoke('gptPool.open', railAction.getAttribute('data-id'));
        return;
      }
      const settingsAction = e.target.closest?.('[data-af-settings]');
      if (settingsAction) {
        const action = settingsAction.getAttribute('data-af-settings');
        if (action === 'api') clickMethod('api');
        if (action === 'pool') clickMethod('chat');
        if (action === 'open-gpts') {
          setOpen(true);
          refresh();
        }
        setTimeout(updateSettings, 0);
        return;
      }
      const item = e.target.closest?.('.rail-item');
      if (!item || item.id === NAV_ID) return;
      if (open) setOpen(false);
    }, true);
    window.addEventListener('af-overlay', (e) => {
      if (e.detail !== 'gpts' && open) setOpen(false);
    });
    window.applyflow?.on('gptPool:status', (next) => {
      pool = next;
      syncPoolFlag();
      if (open) render();
      updateRail();
      updateSettings();
      retryEligibleScan();
    });
    window.applyflow?.on('claudeChat:status', () => refresh());
    window.applyflow?.on('deepseekChat:status', () => refresh());
    refresh();
    setInterval(refresh, 2500);
    setInterval(retryEligibleScan, 2000);
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start, { once: true });
  else start();
})();

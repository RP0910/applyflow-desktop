// Settings tabs, including a password-protected CV prompt tab.
(() => {
  if (window.__afCvPrompt) return;
  window.__afCvPrompt = true;

  const TABS_ID = 'af-settings-tabs';
  const PANEL_ID = 'af-settings-cv-prompt';
  const TAB_KEY = 'af-settings-tab';
  let state = null;
  let draft = '';
  let fileName = '';
  let revealed = false;
  let mounting = false;
  let scheduled = false;
  let observer = null;
  let busy = '';
  let dirty = false;
  let activeTab = sessionStorage.getItem(TAB_KEY) || 'resume';

  const invoke = (method, ...args) => window.applyflow?.invoke(method, ...args);

  const TABS = [
    { id: 'resume', label: 'Resume generation', match: ['usage-h', 'set-ai'] },
    { id: 'applying', label: 'Applying', match: ['set-apply'] },
    { id: 'documents', label: 'Documents', match: ['set-docs', 'set-dl'] },
    { id: 'privacy', label: 'Privacy', match: ['set-privacy'] },
    { id: 'followups', label: 'Follow-ups', match: ['set-misc'] },
    { id: 'data', label: 'Data', match: ['dm-h', 'am-review-h', 'af-mind-status-h'] },
    { id: 'cv', label: 'CV prompt', match: [] },
  ];

  const style = document.createElement('style');
  style.textContent = `
    #${TABS_ID} {
      display: flex; flex-wrap: wrap; gap: 6px; margin: 0 0 16px;
    }
    #${TABS_ID} button {
      all: unset; cursor: pointer; padding: 7px 12px; border-radius: 999px;
      border: 1px solid var(--border, #e4e7eb); background: var(--surface, #fff);
      color: var(--ink-2, #52606d); font-size: 13px; font-weight: 600;
    }
    #${TABS_ID} button[aria-selected="true"] {
      background: var(--blue-strong, #0f5f75); border-color: var(--blue-strong, #0f5f75); color: #fff;
    }
    #${PANEL_ID} { display: none; }
    #${PANEL_ID}.af-on { display: block; }
    #${PANEL_ID} .af-row { display: flex; gap: 8px; flex-wrap: wrap; margin: 0 0 12px; align-items: center; }
    #${PANEL_ID} .af-meta { color: var(--ink-2, #52606d); font-size: 12px; margin: 0 0 10px; }
    #${PANEL_ID} .af-lock {
      background: var(--surface, #fff); border: 1px solid var(--border, #e4e7eb);
      border-radius: 12px; padding: 14px 16px; margin-bottom: 12px;
    }
    #${PANEL_ID} label { display: block; font-size: 13px; font-weight: 600; margin: 0 0 6px; }
    #${PANEL_ID} input[type="password"], #${PANEL_ID} input[type="text"] {
      width: min(360px, 100%); box-sizing: border-box; margin: 0 0 10px;
      padding: 8px 10px; border: 1px solid var(--border, #e4e7eb); border-radius: 8px;
    }
    #${PANEL_ID} textarea {
      width: 100%; min-height: 360px; box-sizing: border-box; resize: vertical;
      font: 12.5px/1.45 ui-monospace, SFMono-Regular, Consolas, monospace;
      padding: 12px; border: 1px solid var(--border, #e4e7eb); border-radius: 12px;
      background: var(--surface, #fff); color: var(--ink, #1f2933);
    }
    .af-settings-tab-hide { display: none !important; }
    details.af-more-tab { border: 0; padding: 0; background: transparent; box-shadow: none; }
    details.af-more-tab > summary { display: none !important; }
  `;

  const ensureStyle = () => {
    if (!style.isConnected) (document.head || document.documentElement).appendChild(style);
  };

  const escapeHtml = (value) => String(value ?? '').replace(/[&<>"']/g, (ch) => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
  }[ch]));

  const settingsPage = () => {
    const heading = [...document.querySelectorAll('h1')].find((el) => (el.textContent || '').trim() === 'Settings');
    return heading?.parentElement || null;
  };

  const sectionFor = (id) =>
    document.querySelector(`section[aria-labelledby="${id}"]`)
    || document.getElementById(id)?.closest('section')
    || null;

  const sectionTitle = (section) => (section.querySelector('h2, h3, .section-title')?.textContent || '').replace(/\s+/g, ' ').trim();

  const tabForTitle = (title) => {
    if (/Claude token usage|Resume generation/i.test(title)) return 'resume';
    if (/^Applying$/i.test(title)) return 'applying';
    if (/^Documents$|^Saved documents$/i.test(title)) return 'documents';
    if (/^Privacy$/i.test(title)) return 'privacy';
    if (/^Follow-ups$/i.test(title)) return 'followups';
    if (/^Data management$|^ApplyMind needs you|^ApplyMind model/i.test(title)) return 'data';
    return '';
  };

  const statusLine = () => {
    if (!state) return 'Loading CV prompt status…';
    const source = state.usingCustom
      ? `Using a saved custom CV prompt${state.fileName ? ` from ${state.fileName}` : ''}.`
      : 'Using the built-in CV prompt.';
    const lock = state.passwordSet
      ? (state.unlocked || revealed ? 'Unlocked for this session.' : 'Locked.')
      : 'Set a password before viewing, changing, or downloading it.';
    return `${source} ${lock}`;
  };

  const passwordValue = (name) => document.querySelector(`#${PANEL_ID} [data-af-cv="${name}"]`)?.value || '';

  const hidePrompt = () => {
    revealed = false;
    draft = '';
    dirty = false;
  };

  const renderPanel = () => {
    const panel = document.getElementById(PANEL_ID);
    if (!panel) return;
    panel.dataset.ready = '1';
    const unlocked = !!(state?.passwordSet && (state.unlocked || revealed));
    panel.innerHTML = `
      <section class="card stack" aria-labelledby="af-cv-heading">
        <h2 class="section-title" id="af-cv-heading">CV prompt</h2>
        <p class="hint">The CV prompt stays hidden. Set a password to view, edit, upload, or download it. ApplyFlow still adds the candidate, job description, and JSON contract when it generates a CV.</p>
        <p class="af-meta">${escapeHtml(statusLine())}${dirty ? ' Unsaved changes.' : ''}</p>
        ${!state?.passwordSet ? `
          <div class="af-lock">
            <label for="af-cv-new-pass">New password</label>
            <input id="af-cv-new-pass" type="password" data-af-cv="new-pass" autocomplete="new-password" />
            <label for="af-cv-confirm-pass">Confirm password</label>
            <input id="af-cv-confirm-pass" type="password" data-af-cv="confirm-pass" autocomplete="new-password" />
            <div class="af-row">
              <button type="button" class="btn btn-primary" data-af-cv="set-password">Set password</button>
            </div>
          </div>
        ` : !unlocked ? `
          <div class="af-lock">
            <label for="af-cv-pass">Password</label>
            <input id="af-cv-pass" type="password" data-af-cv="pass" autocomplete="current-password" />
            <div class="af-row">
              <button type="button" class="btn btn-primary" data-af-cv="unlock">Unlock</button>
            </div>
          </div>
        ` : `
          <div class="af-row">
            <button type="button" class="btn btn-primary" data-af-cv="upload">Upload prompt</button>
            <button type="button" class="btn btn-primary" data-af-cv="save">Save and apply</button>
            <button type="button" class="btn" data-af-cv="builtin">Load built-in prompt</button>
            <button type="button" class="btn" data-af-cv="restore">Restore built-in prompt</button>
            <button type="button" class="btn" data-af-cv="download">Download</button>
            <button type="button" class="btn" data-af-cv="lock">Lock</button>
          </div>
          <textarea data-af-cv="text" spellcheck="false">${escapeHtml(draft)}</textarea>
          <div class="af-lock" style="margin-top:12px">
            <label for="af-cv-current-pass">Current password</label>
            <input id="af-cv-current-pass" type="password" data-af-cv="current-pass" autocomplete="current-password" />
            <label for="af-cv-change-pass">New password</label>
            <input id="af-cv-change-pass" type="password" data-af-cv="change-pass" autocomplete="new-password" />
            <label for="af-cv-change-confirm">Confirm new password</label>
            <input id="af-cv-change-confirm" type="password" data-af-cv="change-confirm" autocomplete="new-password" />
            <div class="af-row">
              <button type="button" class="btn" data-af-cv="change-password">Change password</button>
            </div>
          </div>
        `}
        ${busy ? `<p class="af-meta">${escapeHtml(busy)}</p>` : ''}
      </section>
    `;
  };

  const applyTabs = () => {
    const page = settingsPage();
    if (!page) {
      document.getElementById(TABS_ID)?.remove();
      document.getElementById(PANEL_ID)?.remove();
      if (revealed) {
        hidePrompt();
        invoke('cvPrompt.lock').catch(() => {});
      }
      return;
    }
    let tabs = document.getElementById(TABS_ID);
    if (!tabs) {
      tabs = document.createElement('div');
      tabs.id = TABS_ID;
      tabs.setAttribute('role', 'tablist');
      tabs.setAttribute('aria-label', 'Settings sections');
    }
    const heading = [...page.querySelectorAll('h1')].find((el) => (el.textContent || '').trim() === 'Settings');
    const lede = heading?.nextElementSibling;
    const anchor = lede && lede.tagName !== 'SECTION' ? lede : heading;
    if (anchor && tabs.previousElementSibling !== anchor) anchor.after(tabs);
    else if (!tabs.isConnected) page.insertBefore(tabs, page.firstChild);

    const tabSig = `${activeTab}|${TABS.map((tab) => tab.id).join(',')}`;
    if (tabs.dataset.sig !== tabSig) {
      tabs.innerHTML = TABS.map((tab) => `
        <button type="button" role="tab" data-af-tab="${tab.id}" aria-selected="${activeTab === tab.id ? 'true' : 'false'}">${escapeHtml(tab.label)}</button>
      `).join('');
      tabs.dataset.sig = tabSig;
    }

    let panel = document.getElementById(PANEL_ID);
    if (!panel) {
      panel = document.createElement('div');
      panel.id = PANEL_ID;
    }
    if (panel.previousElementSibling !== tabs) tabs.after(panel);

    const claimed = new Set();
    for (const tab of TABS) {
      for (const id of tab.match) {
        const section = sectionFor(id);
        if (!section) continue;
        claimed.add(section);
        section.classList.toggle('af-settings-tab-hide', activeTab !== tab.id);
      }
    }
    [...page.querySelectorAll('section')].forEach((section) => {
      if (section.closest(`#${PANEL_ID}`)) return;
      const tab = tabForTitle(sectionTitle(section));
      if (tab) {
        claimed.add(section);
        section.classList.toggle('af-settings-tab-hide', activeTab !== tab);
        return;
      }
      if (!claimed.has(section)) section.classList.toggle('af-settings-tab-hide', activeTab !== 'resume');
    });
    const moreTabs = new Set(['documents', 'privacy', 'followups']);
    [...page.querySelectorAll('details.card')].forEach((card) => {
      const summary = (card.querySelector('summary')?.textContent || '').trim();
      if (summary !== 'More settings') return;
      const showMore = activeTab === 'resume' || moreTabs.has(activeTab);
      card.classList.toggle('af-settings-tab-hide', !showMore);
      card.classList.toggle('af-more-tab', moreTabs.has(activeTab));
      if (moreTabs.has(activeTab)) card.open = true;
      const body = card.querySelector(':scope > .stack') || card.querySelector('.stack');
      if (!body) return;
      [...body.children].forEach((child) => {
        if (activeTab === 'resume' || !moreTabs.has(activeTab)) {
          child.classList.remove('af-settings-tab-hide');
          return;
        }
        if (child.matches('section')) {
          const tab = tabForTitle(sectionTitle(child));
          child.classList.toggle('af-settings-tab-hide', tab !== activeTab);
        } else {
          child.classList.add('af-settings-tab-hide');
        }
      });
    });
    panel.classList.toggle('af-on', activeTab === 'cv');
    if (activeTab === 'cv' && panel.dataset.ready !== '1') renderPanel();
  };

  const refresh = async () => {
    try {
      state = await invoke('cvPrompt.status');
      applyTabs();
      if (activeTab === 'cv' && !dirty) {
        const panel = document.getElementById(PANEL_ID);
        if (panel && !panel.contains(document.activeElement)) renderPanel();
      }
    } catch {
      /* screens or bridge are still starting */
    }
  };

  const reveal = async (password) => {
    const next = await invoke('cvPrompt.reveal', password || '');
    draft = next?.text || '';
    revealed = true;
    dirty = false;
  };

  const decodeFile = (bytes) => {
    if (!bytes) return '';
    if (typeof bytes === 'string') return bytes;
    if (bytes.__afBytes) {
      const bin = atob(bytes.__afBytes);
      const view = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) view[i] = bin.charCodeAt(i);
      return new TextDecoder('utf-8').decode(view);
    }
    const view = bytes instanceof Uint8Array ? bytes : new Uint8Array(bytes);
    return new TextDecoder('utf-8').decode(view);
  };

  const readDraft = () => {
    const box = document.querySelector(`#${PANEL_ID} textarea[data-af-cv="text"]`);
    if (box) draft = box.value;
  };

  const setPassword = async () => {
    const password = passwordValue('new-pass');
    const confirm = passwordValue('confirm-pass');
    busy = 'Saving password…';
    renderPanel();
    try {
      state = await invoke('cvPrompt.setPassword', {
        password,
        confirm,
      });
      await reveal('');
      busy = 'Password saved. The CV prompt is unlocked for this session.';
    } catch (e) {
      busy = e instanceof Error ? e.message : 'Could not set the password.';
    }
    renderPanel();
  };

  const unlock = async () => {
    const password = passwordValue('pass');
    busy = 'Unlocking…';
    renderPanel();
    try {
      state = await invoke('cvPrompt.unlock', password);
      await reveal(password);
      busy = 'Unlocked. The prompt stays hidden again after you lock it or leave this tab.';
    } catch (e) {
      hidePrompt();
      busy = e instanceof Error ? e.message : 'Could not unlock the CV prompt.';
    }
    renderPanel();
  };

  const lock = async () => {
    readDraft();
    try { state = await invoke('cvPrompt.lock'); } catch { /* already leaving */ }
    hidePrompt();
    busy = 'Locked. The CV prompt is hidden.';
    renderPanel();
  };

  const upload = async () => {
    const picked = await invoke('files.pickOpen', {
      filters: [{ name: 'CV prompt', extensions: ['txt', 'md', 'prompt'] }, { name: 'All files', extensions: ['*'] }],
    });
    if (!picked) return;
    draft = decodeFile(picked.bytes);
    fileName = picked.name || '';
    dirty = true;
    busy = `Loaded ${fileName || 'prompt file'}. Save and apply to use it for CV generation.`;
    renderPanel();
  };

  const save = async () => {
    readDraft();
    busy = 'Saving CV prompt…';
    renderPanel();
    try {
      state = await invoke('cvPrompt.save', { text: draft, fileName, password: '' });
      dirty = false;
      busy = 'Saved. New CV jobs will use this prompt.';
    } catch (e) {
      busy = e instanceof Error ? e.message : 'Could not save the CV prompt.';
    }
    renderPanel();
  };

  const restore = async () => {
    busy = 'Restoring the built-in CV prompt…';
    renderPanel();
    try {
      state = await invoke('cvPrompt.clear', '');
      await reveal('');
      fileName = '';
      busy = 'Restored the built-in CV prompt.';
    } catch (e) {
      busy = e instanceof Error ? e.message : 'Could not restore the built-in prompt.';
    }
    renderPanel();
  };

  const download = async () => {
    try {
      const file = await invoke('cvPrompt.download', '');
      await invoke('files.saveAs', {
        defaultName: file?.fileName || 'cv-prompt.txt',
        filters: [{ name: 'CV prompt', extensions: ['txt'] }],
        bytes: new TextEncoder().encode(file?.text || ''),
      });
      busy = 'Download finished.';
    } catch (e) {
      busy = e instanceof Error ? e.message : 'Could not download the CV prompt.';
    }
    renderPanel();
  };

  const changePassword = async () => {
    const current = passwordValue('current-pass');
    const password = passwordValue('change-pass');
    const confirm = passwordValue('change-confirm');
    busy = 'Changing password…';
    renderPanel();
    try {
      state = await invoke('cvPrompt.changePassword', {
        current,
        password,
        confirm,
      });
      busy = 'Password changed.';
    } catch (e) {
      busy = e instanceof Error ? e.message : 'Could not change the password.';
    }
    renderPanel();
  };

  const loadBuiltin = async () => {
    try {
      const builtin = await invoke('cvPrompt.revealBuiltin', '');
      draft = builtin?.text || '';
      fileName = '';
      dirty = true;
      busy = 'Loaded the built-in prompt into the editor. Save and apply to use this text.';
    } catch (e) {
      busy = e instanceof Error ? e.message : 'Could not load the built-in prompt.';
    }
    renderPanel();
  };

  const selectTab = async (id) => {
    if (activeTab === 'cv' && id !== 'cv' && revealed) await lock();
    activeTab = id;
    sessionStorage.setItem(TAB_KEY, id);
    if (id === 'cv') {
      const panel = document.getElementById(PANEL_ID);
      if (panel) panel.dataset.ready = '';
      await refresh();
      renderPanel();
    } else applyTabs();
  };

  const mount = () => {
    if (mounting) return;
    mounting = true;
    observer?.disconnect();
    try {
      ensureStyle();
      document.getElementById('af-cv-nav')?.remove();
      document.getElementById('af-cv-view')?.remove();
      document.querySelector('.desktop')?.classList.remove('af-cv-open');
      applyTabs();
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
    document.addEventListener('click', async (e) => {
      const tab = e.target.closest?.('[data-af-tab]');
      if (tab) {
        e.preventDefault();
        await selectTab(tab.getAttribute('data-af-tab'));
        return;
      }
      const actionEl = e.target.closest?.('[data-af-cv]');
      if (!actionEl || actionEl.matches('input, textarea')) return;
      const action = actionEl.getAttribute('data-af-cv');
      if (action === 'set-password') await setPassword();
      if (action === 'unlock') await unlock();
      if (action === 'lock') await lock();
      if (action === 'upload') await upload();
      if (action === 'save') await save();
      if (action === 'builtin') await loadBuiltin();
      if (action === 'restore') await restore();
      if (action === 'download') await download();
      if (action === 'change-password') await changePassword();
    }, true);
    document.addEventListener('input', (e) => {
      if (e.target?.matches?.(`#${PANEL_ID} textarea[data-af-cv="text"]`)) {
        draft = e.target.value;
        dirty = true;
      }
    });
    document.addEventListener('keydown', async (e) => {
      if (e.key !== 'Enter') return;
      if (e.target?.matches?.('[data-af-cv="pass"]')) {
        e.preventDefault();
        await unlock();
      }
      if (e.target?.matches?.('[data-af-cv="confirm-pass"]')) {
        e.preventDefault();
        await setPassword();
      }
    });
    refresh();
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start, { once: true });
  else start();
})();

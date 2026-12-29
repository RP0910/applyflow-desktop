// Auto Apply progress and the paused-job retry list. The compiled screens do not include this view.
(() => {
  if (window.__afAutoApply) return;
  window.__afAutoApply = true;

  const VIEW_ID = 'af-auto-view';
  const NAV_ID = 'af-auto-nav';
  const STRIP_ID = 'af-auto-strip';
  let status = null;
  let open = false;
  let mounting = false;
  let scheduled = false;
  let observer = null;

  const invoke = (method, ...args) => window.applyflow?.invoke(method, ...args);

  const style = document.createElement('style');
  style.textContent = `
    #${VIEW_ID} {
      display: none; height: 100vh; min-width: 0; overflow: auto;
      background: var(--panel, #f6f7f8); padding: 28px 32px 40px;
      grid-column: 2; grid-row: 1 / -1;
    }
    .desktop.af-auto-open > .apply-view,
    .desktop.af-auto-open > :not(.rail):not(#${VIEW_ID}) { display: none !important; }
    .desktop.af-auto-open > #${VIEW_ID} { display: block; }
    #${VIEW_ID} h1 { margin: 0 0 6px; font-size: 22px; }
    #${VIEW_ID} .af-lede { margin: 0 0 18px; color: var(--ink-2, #52606d); }
    #${VIEW_ID} .af-row { display: flex; gap: 8px; flex-wrap: wrap; margin-bottom: 16px; }
    #${VIEW_ID} .af-stats { display: flex; gap: 10px; flex-wrap: wrap; margin-bottom: 18px; }
    #${VIEW_ID} .af-stat {
      background: var(--surface, #fff); border: 1px solid var(--border, #e4e7eb);
      border-radius: 10px; padding: 10px 12px; min-width: 92px;
    }
    #${VIEW_ID} .af-stat strong { display: block; font-size: 18px; }
    #${VIEW_ID} .af-stat span { color: var(--ink-2, #52606d); font-size: 12px; }
    #${VIEW_ID} .af-card {
      background: var(--surface, #fff); border: 1px solid var(--border, #e4e7eb);
      border-radius: 12px; padding: 14px 16px; margin-bottom: 10px;
    }
    #${VIEW_ID} .af-card h2 { margin: 0 0 4px; font-size: 15px; }
    #${VIEW_ID} .af-meta { color: var(--ink-2, #52606d); font-size: 12px; margin-bottom: 6px; }
    #${VIEW_ID} .af-reason { margin: 0 0 10px; }
    #${VIEW_ID} .af-empty { color: var(--ink-2, #52606d); }
    #${VIEW_ID} .af-choice, #af-auto-problem .af-choice {
      display: flex; gap: 8px; align-items: flex-start; margin: 8px 0 0; font-size: 13px; color: var(--ink, #1f2933);
    }
    #${VIEW_ID} .af-choice input, #af-auto-problem .af-choice input { margin-top: 2px; }
    #af-auto-problem {
      background: var(--surface, #fff); border: 1px solid var(--border, #e4e7eb);
      border-radius: 12px; padding: 14px 16px; margin: 12px 0;
    }
    #af-auto-problem h2 { margin: 0 0 4px; font-size: 15px; }
    #af-auto-problem p { margin: 0 0 8px; color: var(--ink-2, #52606d); font-size: 13px; }
    #${STRIP_ID} {
      display: none; flex: 0 0 auto; width: 100%; margin: 0; padding: 8px 12px;
      border-bottom: 1px solid var(--border, #e4e7eb);
      background: var(--blue-wash, #e8f4f7); color: var(--ink, #1f2933); font-size: 12px;
    }
    #${STRIP_ID}.is-on { display: block; }
    #${NAV_ID} .af-count {
      margin-left: auto; min-width: 18px; padding: 0 6px; border-radius: 999px;
      background: var(--blue, #007595); color: #fff; font-size: 11px; line-height: 18px; text-align: center;
    }
  `;

  const ensureStyle = () => {
    if (!style.isConnected) (document.head || document.documentElement).appendChild(style);
  };

  const pausedCount = () => status?.queue?.paused || 0;
  const onProblem = () => status?.onProblem === 'continue' ? 'continue' : 'stop';
  const problemChoices = (name) => `
    <label class="af-choice"><input type="radio" name="${name}" data-af="on-problem" value="stop" ${onProblem() === 'stop' ? 'checked' : ''}> Stop and wait so I can finish this application</label>
    <label class="af-choice"><input type="radio" name="${name}" data-af="on-problem" value="continue" ${onProblem() === 'continue' ? 'checked' : ''}> Continue to the next application</label>
  `;
  const saveOnProblem = async (mode) => {
    const settings = await invoke('kv.get', 'applyflow.settings.v1');
    const next = settings && typeof settings === 'object' && !Array.isArray(settings) ? { ...settings } : {};
    next.autoApplyOnProblem = mode === 'continue' ? 'continue' : 'stop';
    await invoke('kv.set', 'applyflow.settings.v1', next);
    await refresh();
  };

  const jobLine = (job) => {
    const company = job.company ? ` @ ${job.company}` : '';
    return `${job.title || 'Jobright job'}${company}`;
  };

  const pausedReason = (reason) => {
    const text = String(reason || '').trim();
    if (!text) return 'This job needs you before it can be submitted.';
    if (/\u2026$|\.\.\.$/.test(text) || /company name research/i.test(text) || /^(Starting|Waiting|Researching|Generating|Writing|Opening|Reading|Tailoring|Preparing|Applying|Filling)\b/i.test(text) || /^Jobright list:/i.test(text)) {
      return 'Stopped before this job finished.';
    }
    return text;
  };

  const render = () => {
    const view = document.getElementById(VIEW_ID);
    if (!view) return;
    mounting = true;
    try {
    const queue = status?.queue || {};
    const paused = queue.pausedJobs || [];
    const running = !!status?.running;
    view.innerHTML = `
      <h1>Auto Apply</h1>
      <p class="af-lede">Jobright Autofill jobs run one after another. If ApplyMind does not know a question, ApplyFlow reads the field and its options, asks a connected GPT, fills the recommended answer, and trains ApplyMind. Resume Ready applications reuse the tailored resume already saved for that job.</p>
      <div class="af-card">
        <h2>When a job has a problem</h2>
        <p class="af-meta">A paused application stays open when Auto Apply stops, so you can finish it and ApplyMind can learn the answers.</p>
        ${problemChoices('af-auto-problem-view')}
      </div>
      <div class="af-row">
        <button type="button" class="btn btn-primary" data-af="start" ${running ? 'disabled' : ''}>Start Auto Apply</button>
        <button type="button" class="btn btn-primary" data-af="resume-ready" ${running ? 'disabled' : ''}>Apply Resume Ready</button>
        <button type="button" class="btn" data-af="stop" ${running ? '' : 'disabled'}>Stop</button>
        <button type="button" class="btn" data-af="retry-all" ${paused.length ? '' : 'disabled'}>Retry paused jobs</button>
      </div>
      <div class="af-stats">
        <div class="af-stat"><strong>${running ? 'Running' : 'Idle'}</strong><span>Status</span></div>
        <div class="af-stat"><strong>${queue.queued || 0}</strong><span>Queued</span></div>
        <div class="af-stat"><strong>${queue.applied || 0}</strong><span>Applied</span></div>
        <div class="af-stat"><strong>${queue.paused || 0}</strong><span>Paused</span></div>
        <div class="af-stat"><strong>${queue.skipped || 0}</strong><span>Skipped</span></div>
      </div>
      <div class="af-card">
        <h2>Current progress</h2>
        <p class="af-reason">${status?.label || 'Idle'}</p>
        <div class="af-meta">${status?.appliedToday || 0} applied today · daily limit ${status?.dailyCap || 25}</div>
      </div>
      <h2 style="margin:22px 0 10px;font-size:16px">Paused jobs to retry</h2>
      ${paused.length ? paused.map((job) => `
        <div class="af-card">
          <h2>${escapeHtml(jobLine(job))}</h2>
          <div class="af-meta">${escapeHtml(job.updatedAt ? new Date(job.updatedAt).toLocaleString() : '')}</div>
          <p class="af-reason">${escapeHtml(pausedReason(job.reason))}</p>
          <div class="af-row">
            <button type="button" class="btn btn-primary" data-af="retry-one" data-key="${escapeHtml(job.jobKey)}">Retry this job</button>
            <button type="button" class="btn" data-af="open" data-url="${escapeHtml(job.url || '')}">Open job</button>
          </div>
        </div>
      `).join('') : '<p class="af-empty">No paused jobs. Auto Apply will keep going through the Jobright list.</p>'}
    `;
    } finally {
      mounting = false;
    }
  };

  const escapeHtml = (value) => String(value ?? '').replace(/[&<>"']/g, (ch) => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
  }[ch]));

  const setOpen = (next) => {
    open = next;
    const desktop = document.querySelector('.desktop');
    desktop?.classList.toggle('af-auto-open', open);
    const nav = document.getElementById(NAV_ID);
    if (nav) {
      if (open) nav.setAttribute('aria-current', 'page');
      else nav.removeAttribute('aria-current');
    }
    if (open) {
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
      status = await invoke('autoApply.status');
      const nav = document.getElementById(NAV_ID);
      const count = nav?.querySelector('.af-count');
      if (count) {
        const n = pausedCount();
        count.hidden = n === 0;
        count.textContent = String(n);
      }
      const strip = document.getElementById(STRIP_ID);
      if (strip) {
        const running = !!status?.running;
        strip.classList.toggle('is-on', running);
        strip.textContent = running ? `Auto Apply: ${status.label || 'Working…'}` : '';
      }
      if (open) render();
      mountSettings();
    } catch {
      /* screens or bridge are still starting */
    }
  };

  const mountNav = () => {
    const rail = document.querySelector('.rail');
    if (!rail || document.getElementById(NAV_ID)) return;
    const apply = [...rail.querySelectorAll('.rail-item')].find((el) => (el.textContent || '').trim() === 'Apply');
    const button = document.createElement('button');
    button.type = 'button';
    button.id = NAV_ID;
    button.className = 'rail-item';
    button.innerHTML = `<svg width="16" height="16" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M3 8h10M9 4l4 4-4 4"></path></svg> Auto Apply <span class="af-count" hidden>0</span>`;
    button.addEventListener('click', (e) => {
      e.preventDefault();
      e.stopPropagation();
      setOpen(true);
      refresh();
    });
    if (apply?.nextSibling) rail.insertBefore(button, apply.nextSibling);
    else rail.appendChild(button);
  };

  const mountView = () => {
    const desktop = document.querySelector('.desktop');
    if (!desktop || document.getElementById(VIEW_ID)) return;
    const view = document.createElement('section');
    view.id = VIEW_ID;
    view.addEventListener('click', async (e) => {
      const button = e.target.closest('[data-af]');
      if (!button) return;
      const action = button.getAttribute('data-af');
      if (action === 'on-problem') {
        await saveOnProblem(button.value);
        return;
      }
      if (action === 'start') {
        await invoke('autoApply.start');
        setOpen(false);
      }
      if (action === 'resume-ready') {
        await invoke('autoApply.startResumeReady');
        setOpen(false);
      }
      if (action === 'stop') await invoke('autoApply.stop');
      if (action === 'retry-all') {
        await invoke('autoApply.retryPaused');
        setOpen(false);
      }
      if (action === 'retry-one') {
        await invoke('autoApply.retryPaused', button.getAttribute('data-key'));
        setOpen(false);
      }
      if (action === 'open') {
        const url = button.getAttribute('data-url');
        if (url) {
          setOpen(false);
          await invoke('dice.navigate', url);
        }
      }
      await refresh();
    });
    desktop.appendChild(view);
  };

  const mountSettings = () => {
    const section = document.querySelector('section[aria-labelledby="set-apply"]');
    if (!section) return;
    let card = document.getElementById('af-auto-problem');
    if (!card) {
      card = document.createElement('div');
      card.id = 'af-auto-problem';
      card.addEventListener('change', async (e) => {
        const input = e.target.closest('[data-af="on-problem"]');
        if (input) await saveOnProblem(input.value);
      });
      section.appendChild(card);
    }
    const signature = onProblem();
    if (card.dataset.mode === signature) return;
    card.dataset.mode = signature;
    card.innerHTML = `<h2>When Auto Apply hits a problem</h2><p>Stop and leave the application open, or continue to the next job.</p>${problemChoices('af-auto-problem-settings')}`;
  };

  const mountStrip = () => {
    const host = document.querySelector('.apply-panel .panel') || document.querySelector('.apply-panel');
    if (!host) return;
    let strip = document.getElementById(STRIP_ID);
    if (!strip) {
      strip = document.createElement('div');
      strip.id = STRIP_ID;
    }
    if (strip.parentElement !== host) host.insertBefore(strip, host.firstChild);
  };

  const mount = () => {
    if (mounting) return;
    mounting = true;
    observer?.disconnect();
    try {
      ensureStyle();
      mountNav();
      mountView();
      mountStrip();
      mountSettings();
      const desktop = document.querySelector('.desktop');
      if (desktop) desktop.classList.toggle('af-auto-open', open);
      if (open) {
        const nav = document.getElementById(NAV_ID);
        nav?.setAttribute('aria-current', 'page');
      }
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
      const item = e.target.closest?.('.rail-item');
      if (!item || item.id === NAV_ID) return;
      if (open) setOpen(false);
    }, true);
    window.applyflow?.on('autoApply:status', (next) => {
      status = next;
      refresh();
    });
    refresh();
    setInterval(refresh, 2500);
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start, { once: true });
  else start();
})();

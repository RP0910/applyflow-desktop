(() => {
  if (window.__afMindStatus) return;
  window.__afMindStatus = true;

  const CARD_ID = 'af-mind-status';
  let timer = 0;
  let busy = false;

  const pct = (value) => (typeof value === 'number' ? `${Math.round(value * 100)}%` : '—');

  const render = (status) => {
    const version = status?.modelVersion || 'not trained';
    const activated = status?.lastTrainActivated ? 'activated' : 'kept previous';
    return `
      <h3 class="section-title" id="af-mind-status-h">ApplyMind model</h3>
      <p class="small muted">ApplyMind remembers answers. GPT answers questions ApplyMind does not know yet. Successful fills are saved and the model retrains.</p>
      <p class="small">Version <span class="strong">${version}</span> · ${status?.records ?? 0} saved answers · ${status?.trainedRecords ?? 0} in the active model · ${status?.patterns ?? 0} patterns · ${status?.verified ?? 0} verified</p>
      <p class="small">Train Top-1 ${pct(status?.trainTop1)} · held-out Top-1 ${pct(status?.heldOutTop1)} · ${status?.heldOutAnswerable ?? 0} held-out questions · last train ${activated}</p>
    `;
  };

  const ensure = async () => {
    if (busy) return;
    const heading = document.getElementById('dm-h') || document.getElementById('am-review-h');
    if (!heading) {
      document.getElementById(CARD_ID)?.remove();
      return;
    }
    const host = heading.closest('section') || heading.parentElement;
    if (!host) return;
    let card = document.getElementById(CARD_ID);
    if (!card) {
      card = document.createElement('div');
      card.id = CARD_ID;
      card.className = 'stack-sm';
      heading.after(card);
    } else if (card.previousElementSibling !== heading) {
      heading.after(card);
    }
    busy = true;
    try {
      const status = await window.applyflow?.invoke('applymind.status');
      const html = render(status || {});
      if (card.innerHTML !== html) card.innerHTML = html;
    } catch (err) {
      card.innerHTML = `<h3 class="section-title" id="af-mind-status-h">ApplyMind model</h3><p class="small muted">${err instanceof Error ? err.message : 'Could not read ApplyMind status.'}</p>`;
    } finally {
      busy = false;
    }
  };

  const schedule = () => {
    clearTimeout(timer);
    timer = setTimeout(ensure, 250);
  };

  const start = () => {
    schedule();
    new MutationObserver(schedule).observe(document.documentElement, { childList: true, subtree: true });
    setInterval(schedule, 8000);
  };

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start, { once: true });
  else start();
})();

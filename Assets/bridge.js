(() => {
  if (window.applyflow) return;
  const pending = new Map();
  const listeners = new Map();
  // A problem found while starting is reported before the screens are ready. It is kept for them.
  const keepUntilHeard = new Set(['applymind:sync-error']);
  const early = new Map();
  let next = 1;

  const encode = (value) => {
    if (value instanceof Uint8Array || value instanceof ArrayBuffer) {
      const bytes = value instanceof ArrayBuffer ? new Uint8Array(value) : value;
      let bin = '';
      for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
      return { __afBytes: btoa(bin) };
    }
    if (Array.isArray(value)) return value.map(encode);
    if (value && typeof value === 'object') {
      const out = {};
      for (const [k, v] of Object.entries(value)) out[k] = encode(v);
      return out;
    }
    return value;
  };

  const decode = (value) => {
    if (value && typeof value === 'object' && typeof value.__afBytes === 'string') {
      const bin = atob(value.__afBytes);
      const bytes = new Uint8Array(bin.length);
      for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
      return bytes;
    }
    if (Array.isArray(value)) return value.map(decode);
    if (value && typeof value === 'object') {
      const out = {};
      for (const [k, v] of Object.entries(value)) out[k] = decode(v);
      return out;
    }
    return value;
  };

  window.chrome.webview.addEventListener('message', (e) => {
    const msg = e.data;
    if (!msg || typeof msg !== 'object') return;
    if (msg.kind === 'result') {
      const waiter = pending.get(msg.id);
      if (!waiter) return;
      pending.delete(msg.id);
      if (msg.error) waiter.reject(new Error(msg.error));
      else waiter.resolve(decode(msg.result));
      return;
    }
    if (msg.kind === 'event') {
      const set = listeners.get(msg.event);
      if (!set?.size) {
        if (keepUntilHeard.has(msg.event)) early.set(msg.event, msg.payload);
        return;
      }
      for (const cb of set) cb(decode(msg.payload));
    }
  });

  window.applyflow = {
    invoke: (method, ...args) => new Promise((resolve, reject) => {
      const id = next++;
      pending.set(id, { resolve, reject });
      window.chrome.webview.postMessage({ kind: 'invoke', id, method, args: encode(args) });
    }),
    on: (event, cb) => {
      const allowed = new Set(['dice:event', 'dice:state', 'browser:tabs', 'app:navigate', 'claudeChat:status', 'deepseekChat:status', 'gptPool:status', 'sync:progress', 'applymind:sync-error', 'autoApply:status']);
      if (!allowed.has(event)) throw new Error(`Unknown event ${event}`);
      if (!listeners.has(event)) listeners.set(event, new Set());
      listeners.get(event).add(cb);
      if (early.has(event)) {
        cb(decode(early.get(event)));
        early.delete(event);
      }
      return () => listeners.get(event)?.delete(cb);
    },
  };
})();

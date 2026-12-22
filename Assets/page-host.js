// Runs in ApplyFlow's own isolated world on the job page (see Browser/PageChannel.cs), before dice-page.js.
// The page shares the document with this world but cannot see these objects or call the app through them.
(() => {
  if (globalThis.__afHost) return;
  const listeners = [];
  const pending = new Map();
  const outbox = [];
  let waiting = null;
  let next = 0;

  const flush = () => JSON.stringify(outbox.splice(0));
  const callHost = (message) => {
    outbox.push(message);
    if (!waiting) return;
    const resolve = waiting;
    waiting = null;
    resolve(flush());
  };

  // The app keeps one of these open and gets the next messages as its result.
  globalThis.__afPump = () => (outbox.length ? flush() : new Promise((resolve) => { waiting = resolve; }));
  globalThis.__afReply = (id, body) => {
    const waiter = pending.get(id);
    if (!waiter) return;
    pending.delete(id);
    if (body && body.error) waiter.reject(new Error(body.error));
    else waiter.resolve(body ? body.result : undefined);
  };
  globalThis.__afDeliver = (channel, payload) => {
    for (const listener of listeners) if (listener.channel === channel) listener.cb(null, payload);
  };

  globalThis.__afHost = {
    invoke(channel, req) {
      const id = ++next;
      return new Promise((resolve, reject) => {
        pending.set(id, { resolve, reject });
        callHost({ kind: 'invoke', id, channel, req });
      });
    },
    send(channel, payload) { callHost({ kind: 'send', channel, payload }); },
    on(channel, cb) { listeners.push({ channel, cb }); },
  };
})();

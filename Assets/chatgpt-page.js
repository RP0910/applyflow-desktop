globalThis.__afChatGpt = (function () {
  function sleep(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }
  function visible(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width >= 16 && r.height >= 16;
  }
  function composer() {
    var nodes = [
      document.querySelector('#prompt-textarea'),
      document.querySelector('div#prompt-textarea[contenteditable="true"]'),
      document.querySelector('[data-testid="prompt-textarea"]'),
      document.querySelector('textarea[name="prompt-textarea"]'),
      document.querySelector('div[contenteditable="true"][id*="prompt" i]'),
      document.querySelector('div[contenteditable="true"][data-placeholder]'),
      document.querySelector('textarea[placeholder*="Message" i]'),
      document.querySelector('textarea[placeholder*="Ask" i]'),
      document.querySelector('div[contenteditable="true"][role="textbox"]'),
      document.querySelector('textarea')
    ];
    for (var i = 0; i < nodes.length; i++) if (nodes[i] && visible(nodes[i])) return nodes[i];
    return null;
  }
  function disabled(el) {
    return !el || el.disabled || el.getAttribute('aria-disabled') === 'true';
  }
  function sendButton() {
    var named = document.querySelector('button[data-testid="send-button"], button[aria-label*="Send prompt" i], button[aria-label*="Send message" i]');
    if (named && visible(named) && !disabled(named)) return named;
    var buttons = document.querySelectorAll('button, [role="button"]');
    var fallback = null;
    for (var i = 0; i < buttons.length; i++) {
      var b = buttons[i];
      if (!visible(b) || disabled(b)) continue;
      var label = ((b.getAttribute('aria-label') || '') + ' ' + (b.getAttribute('title') || '') + ' ' + (b.textContent || '')).replace(/\s+/g, ' ').trim();
      if (/stop|attach|upload|voice|mic|dictat/i.test(label)) continue;
      if (/^send(\s+(prompt|message))?$/i.test(label) || /send/i.test(b.getAttribute('data-testid') || '')) return b;
      if (b.type === 'submit') fallback = b;
    }
    return fallback;
  }
  function stopButton() {
    var named = document.querySelector('button[data-testid="stop-button"], button[aria-label*="Stop generating" i], button[aria-label*="Stop streaming" i]');
    if (named && visible(named)) return named;
    var buttons = document.querySelectorAll('button, [role="button"]');
    for (var i = 0; i < buttons.length; i++) {
      var b = buttons[i];
      if (!visible(b)) continue;
      var label = ((b.getAttribute('aria-label') || '') + ' ' + (b.textContent || '')).replace(/\s+/g, ' ').trim();
      if (/^stop(\s+(generating|responding|response|streaming))?$/i.test(label) || /stop generating/i.test(label)) return b;
    }
    return null;
  }
  function dialogText() {
    return Array.prototype.map.call(document.querySelectorAll('[role="dialog"], [aria-modal="true"]'), function (el) { return el.innerText || ''; }).join('\n');
  }
  function pageText() {
    return ((document.body && document.body.innerText) || '') + '\n' + dialogText();
  }
  function challenge() {
    if (document.querySelector('iframe[src*="captcha" i], iframe[src*="hcaptcha" i], iframe[src*="recaptcha" i], iframe[src*="challenges.cloudflare" i]')) return true;
    return /verify you are human|unusual activity|security check|one more step before you proceed|checking your browser/i.test(limitText());
  }
  function signedOut() {
    if (/auth\.openai\.com|accounts\.google\.com|login\.microsoftonline\.com|appleid\.apple\.com/i.test(location.hostname)) return true;
    if (/\/auth(\/|$)|\/login|\/log-in/i.test(location.pathname)) return true;
    var nodes = document.querySelectorAll('a, button, [role="button"]');
    for (var i = 0; i < nodes.length; i++) {
      var label = ((nodes[i].getAttribute('aria-label') || '') + ' ' + (nodes[i].textContent || '')).replace(/\s+/g, ' ').trim();
      if (/^(log in|sign in|sign up|sign up for free)$/i.test(label)) return true;
    }
    return /log in to get answers|sign up for free|get responses tailored to you/i.test(pageText());
  }
  function usageLimited() {
    return /you.?ve (reached|hit) (your |the )?(free |plus |pro )?(plan )?limit|out of (messages|credits)|usage limit|rate limit|too many requests|try again later|limit resets|no more messages/i.test(limitText());
  }
  function promptTooLong() {
    return /message is too long|please shorten|too many characters|prompt is too long/i.test(limitText());
  }
  function limitText() {
    var clone = document.body ? document.body.cloneNode(true) : null;
    if (!clone) return dialogText();
    var drop = clone.querySelectorAll('[data-message-author-role], article, [data-testid*="conversation" i], nav, textarea, [contenteditable="true"], pre, code');
    for (var i = 0; i < drop.length; i++) drop[i].remove();
    return (clone.innerText || '') + '\n' + dialogText();
  }
  function assistant() {
    var roles = document.querySelectorAll('[data-message-author-role="assistant"]');
    if (roles.length) {
      var lastRole = (roles[roles.length - 1].innerText || '').trim();
      if (lastRole) return lastRole;
    }
    var selectors = [
      '[data-message-author-role="assistant"] .markdown',
      '.agent-turn .markdown',
      'article .markdown',
      '.markdown'
    ];
    for (var s = 0; s < selectors.length; s++) {
      var nodes = document.querySelectorAll(selectors[s]);
      var last = '';
      for (var i = 0; i < nodes.length; i++) {
        var text = (nodes[i].innerText || '').trim();
        if (text) last = text;
      }
      if (last) return last;
    }
    return '';
  }
  function userPrompt() {
    var roles = document.querySelectorAll('[data-message-author-role="user"]');
    if (roles.length) return (roles[roles.length - 1].innerText || '').trim();
    return '';
  }
  function snapshot() {
    var box = composer();
    return {
      href: location.href,
      composer: !!box,
      stop: !!stopButton(),
      assistant: assistant(),
      prompt: userPrompt(),
      fresh: assistant().length > 0,
      model: 'chatgpt',
      challenge: challenge(),
      signedOut: signedOut(),
      usageLimited: usageLimited(),
      promptTooLong: promptTooLong()
    };
  }
  function setValue(el, text) {
    if (!el) return false;
    el.focus();
    if (el.isContentEditable) {
      el.textContent = '';
      document.execCommand('insertText', false, text);
      el.dispatchEvent(new InputEvent('input', { bubbles: true, data: text, inputType: 'insertText' }));
      return (el.innerText || '').length > 0;
    }
    var proto = Object.getOwnPropertyDescriptor(window.HTMLTextAreaElement.prototype, 'value')
      || Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');
    if (proto && proto.set) proto.set.call(el, text);
    else el.value = text;
    el.dispatchEvent(new Event('input', { bubbles: true }));
    el.dispatchEvent(new Event('change', { bubbles: true }));
    return true;
  }
  function clearComposer() {
    var el = composer();
    if (!el) return false;
    return setValue(el, '');
  }
  function insert() {
    var text = String(globalThis.__afPrompt || '');
    var el = composer();
    if (!el || !text) return Promise.resolve(false);
    setValue(el, '');
    return sleep(40).then(function () {
      setValue(el, text);
      var got = el.isContentEditable ? (el.innerText || '') : (el.value || '');
      if (got.length >= Math.min(text.length, 40) && got.indexOf(text.slice(0, 24)) !== -1) return true;
      if (got.length >= text.length * 0.98) return true;
      return false;
    });
  }
  function clickSend() {
    var button = sendButton();
    if (!button) return false;
    button.click();
    return true;
  }
  function clickStop() {
    var button = stopButton();
    if (!button) return false;
    button.click();
    return true;
  }
  function newChat() {
    var nodes = document.querySelectorAll('button, a, [role="button"]');
    for (var i = 0; i < nodes.length; i++) {
      var label = ((nodes[i].getAttribute('aria-label') || '') + ' ' + (nodes[i].textContent || '')).replace(/\s+/g, ' ').trim();
      if (/^new chat$/i.test(label) || /^new conversation$/i.test(label)) {
        nodes[i].click();
        return true;
      }
    }
    return false;
  }
  function readReply() {
    var text = assistant();
    return { ok: text.length > 0, prompt: userPrompt(), text: text, done: !stopButton(), why: text ? '' : 'no reply yet' };
  }
  return { snapshot: snapshot, insert: insert, clearComposer: clearComposer, clickSend: clickSend, clickStop: clickStop, newChat: newChat, readReply: readReply };
})();
true;

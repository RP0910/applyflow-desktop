globalThis.__afGemini = (function () {
  function sleep(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }
  function visible(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width > 40 && r.height > 12;
  }
  function composer() {
    var nodes = [
      document.querySelector('rich-textarea .ql-editor'),
      document.querySelector('rich-textarea [contenteditable="true"]'),
      document.querySelector('.ql-editor[contenteditable="true"]'),
      document.querySelector('div[contenteditable="true"][role="textbox"]'),
      document.querySelector('div[aria-label*="Enter a prompt" i]'),
      document.querySelector('div[aria-label*="Ask Gemini" i]'),
      document.querySelector('textarea[aria-label*="prompt" i]'),
      document.querySelector('textarea[aria-label*="Ask Gemini" i]')
    ];
    for (var i = 0; i < nodes.length; i++) if (nodes[i] && visible(nodes[i])) return nodes[i];
    return null;
  }
  function disabled(el) {
    return !el || el.disabled || el.getAttribute('aria-disabled') === 'true';
  }
  function sendButton() {
    var buttons = document.querySelectorAll('button, [role="button"]');
    var fallback = null;
    for (var i = 0; i < buttons.length; i++) {
      var b = buttons[i];
      if (!visible(b) || disabled(b)) continue;
      var label = ((b.getAttribute('aria-label') || '') + ' ' + (b.getAttribute('title') || '') + ' ' + (b.textContent || '')).replace(/\s+/g, ' ').trim();
      if (/stop|attach|upload|mic|voice|photo/i.test(label)) continue;
      if (/^send(\s+message)?$/i.test(label) || /send message/i.test(label)) return b;
      if (/send/i.test(b.getAttribute('data-test-id') || '') || /send/i.test(b.getAttribute('data-testid') || '')) return b;
      if (b.className && /send-button|sendButton/i.test(String(b.className))) fallback = b;
    }
    return fallback;
  }
  function stopButton() {
    var buttons = document.querySelectorAll('button, [role="button"]');
    for (var i = 0; i < buttons.length; i++) {
      var b = buttons[i];
      if (!visible(b)) continue;
      var label = ((b.getAttribute('aria-label') || '') + ' ' + (b.textContent || '')).replace(/\s+/g, ' ').trim();
      if (/^stop(\s+(generating|responding|response))?$/i.test(label) || /stop generating/i.test(label)) return b;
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
    return /verify you are human|unusual activity|security check|one more step before you proceed/i.test(pageText());
  }
  function unavailable() {
    return /currently supported in your country|not available in your country/i.test(pageText());
  }
  function signedOut() {
    if (/accounts\.google\.com/i.test(location.hostname)) return true;
    if (/\/signin|\/ServiceLogin|\/AccountChooser/i.test(location.pathname + location.search)) return true;
    var nodes = document.querySelectorAll('a, button, [role="button"]');
    var signIn = false;
    for (var i = 0; i < nodes.length; i++) {
      var label = ((nodes[i].getAttribute('aria-label') || '') + ' ' + (nodes[i].textContent || '')).replace(/\s+/g, ' ').trim();
      if (/^sign in$/i.test(label)) { signIn = true; break; }
    }
    var account = document.querySelector('a[aria-label*="Google Account" i], img[alt*="Google Account" i], button[aria-label*="Google Account" i], [aria-label*="Google Account" i]');
    if (signIn && !account) return true;
    return !composer() && /sign in/i.test(pageText()) && /gemini/i.test(pageText());
  }
  function usageLimited() {
    return /rate limit|too many requests|quota exceeded|out of (messages|credits)|usage limit|you.?ve reached your limit|try again later|limit resets/i.test(limitText());
  }
  function limitText() {
    var clone = document.body ? document.body.cloneNode(true) : null;
    if (!clone) return dialogText();
    var drop = clone.querySelectorAll('model-response, message-content, .model-response-text, [data-message-author-role], textarea, [contenteditable="true"], pre, code');
    for (var i = 0; i < drop.length; i++) drop[i].remove();
    return (clone.innerText || '') + '\n' + dialogText();
  }
  function assistant() {
    var selectors = [
      'model-response .markdown',
      'model-response message-content',
      'message-content.model-response-text',
      '[data-message-author-role="assistant"]',
      '.model-response-text',
      'model-response'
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
    var roles = document.querySelectorAll('[data-message-author-role="user"], user-query, .query-text');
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
      model: 'gemini',
      challenge: challenge(),
      signedOut: signedOut(),
      unavailable: unavailable(),
      usageLimited: usageLimited()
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
    if (!button) {
      var el = composer();
      if (!el) return false;
      el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', code: 'Enter', bubbles: true }));
      return true;
    }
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

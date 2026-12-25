globalThis.__afDeepSeek = (function () {
  function sleep(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }
  function visible(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width > 40 && r.height > 12;
  }
  function composer() {
    var nodes = [
      document.querySelector('#chat-input'),
      document.querySelector('textarea#chat-input'),
      document.querySelector('textarea[placeholder*="Message" i]'),
      document.querySelector('textarea[placeholder*="DeepSeek" i]'),
      document.querySelector('div[contenteditable="true"][role="textbox"]'),
      document.querySelector('textarea')
    ];
    for (var i = 0; i < nodes.length; i++) if (nodes[i] && visible(nodes[i])) return nodes[i];
    return null;
  }
  function composerRoot(input) {
    var node = input && input.parentElement;
    for (var depth = 0; node && depth < 16; depth++, node = node.parentElement) {
      if (node === document.body) break;
      if (node.querySelector && (node.querySelector('button.ds-button--primary, div[role="button"].ds-button--primary, .ds-toggle-button'))) return node;
    }
    return document;
  }
  function disabled(el) {
    return !el || el.disabled || el.getAttribute('aria-disabled') === 'true';
  }
  function sendButton() {
    var input = composer();
    var root = composerRoot(input);
    var buttons = root.querySelectorAll('button, [role="button"]');
    var fallback = null;
    for (var i = 0; i < buttons.length; i++) {
      var b = buttons[i];
      if (!visible(b) || disabled(b)) continue;
      var cls = typeof b.className === 'string' ? b.className : '';
      if (/\bds-toggle-button\b/.test(cls)) continue;
      var label = ((b.getAttribute('aria-label') || '') + ' ' + (b.getAttribute('title') || '') + ' ' + (b.textContent || '')).replace(/\s+/g, ' ').trim();
      if (/stop|deepthink|search|attach|upload/i.test(label)) continue;
      if (/^send(\s+message)?$/i.test(label) || /send/i.test(b.getAttribute('data-testid') || '')) return b;
      if (/\bds-button--primary\b/.test(cls)) fallback = b;
    }
    return fallback;
  }
  function stopButton() {
    var buttons = document.querySelectorAll('button, [role="button"]');
    for (var i = 0; i < buttons.length; i++) {
      var b = buttons[i];
      if (!visible(b)) continue;
      var label = ((b.getAttribute('aria-label') || '') + ' ' + (b.textContent || '')).replace(/\s+/g, ' ').trim();
      if (/^stop(\s+(generating|responding|response))?$/i.test(label)) return b;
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
    return /abnormal usage environment|verify you are human|unusual activity|security check|one more step before you proceed/i.test(pageText());
  }
  function signedOut() {
    if (/\/sign_in|\/sign_up/i.test(location.pathname)) return true;
    if (/accounts\.google\.com|login\.microsoftonline\.com|appleid\.apple\.com/i.test(location.hostname)) return true;
    return !composer() && /log in|sign in/i.test(pageText()) && /phone number|email address|password/i.test(pageText());
  }
  function usageLimited() {
    return /rate limit|too many requests|quota exceeded|out of (messages|credits)|usage limit|try again later/i.test(limitText());
  }
  function promptTooLong() {
    return /content is too long|please shorten it/i.test(pageText());
  }
  function limitText() {
    var clone = document.body ? document.body.cloneNode(true) : null;
    if (!clone) return dialogText();
    var drop = clone.querySelectorAll('.ds-markdown, .ds-think-content, [data-message-author-role], textarea, [contenteditable="true"]');
    for (var i = 0; i < drop.length; i++) drop[i].remove();
    return (clone.innerText || '') + '\n' + dialogText();
  }
  function assistant() {
    var nodes = document.querySelectorAll('.ds-markdown');
    var last = '';
    for (var i = 0; i < nodes.length; i++) {
      if (nodes[i].closest && nodes[i].closest('.ds-think-content')) continue;
      var text = (nodes[i].innerText || '').trim();
      if (text) last = text;
    }
    if (last) return last;
    var roles = document.querySelectorAll('[data-message-author-role="assistant"]');
    if (roles.length) return (roles[roles.length - 1].innerText || '').trim();
    return '';
  }
  function userPrompt() {
    var roles = document.querySelectorAll('[data-message-author-role="user"]');
    if (roles.length) return (roles[roles.length - 1].innerText || '').trim();
    return '';
  }
  function thinking() {
    var think = document.querySelector('.ds-think-content');
    return !!(think && visible(think) && stopButton());
  }
  function snapshot() {
    var box = composer();
    return {
      href: location.href,
      composer: !!box,
      stop: !!stopButton() || thinking(),
      assistant: assistant(),
      prompt: userPrompt(),
      fresh: assistant().length > 0,
      model: 'deepseek',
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
    return { ok: text.length > 0, prompt: userPrompt(), text: text, done: !stopButton() && !thinking(), why: text ? '' : 'no reply yet' };
  }
  return { snapshot: snapshot, insert: insert, clearComposer: clearComposer, clickSend: clickSend, clickStop: clickStop, newChat: newChat, readReply: readReply };
})();
true;

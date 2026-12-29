globalThis.__afDeepSeek = (function () {
  function sleep(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }
  function visible(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width >= 16 && r.height >= 16;
  }
  function displayed(el) {
    if (!visible(el)) return false;
    var style = window.getComputedStyle(el);
    return style.display !== 'none' && style.visibility !== 'hidden' && style.opacity !== '0';
  }
  function skipHidden(live, clone) {
    if (!live || !clone) return;
    var liveKids = Array.prototype.slice.call(live.children);
    var cloneKids = Array.prototype.slice.call(clone.children);
    for (var i = 0; i < liveKids.length; i++) {
      var child = liveKids[i];
      var copy = cloneKids[i];
      if (!copy) continue;
      var style = window.getComputedStyle(child);
      if (child.hidden || child.getAttribute('aria-hidden') === 'true' || style.display === 'none' || style.visibility === 'hidden') {
        copy.remove();
        continue;
      }
      skipHidden(child, copy);
    }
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
    var overlay = document.querySelector('#cf-overlay, #challenge-running, #challenge-stage, .cf-browser-verification');
    if (overlay && displayed(overlay)) return true;
    var frames = document.querySelectorAll('iframe[src*="captcha" i], iframe[src*="hcaptcha" i], iframe[src*="recaptcha" i], iframe[src*="challenges.cloudflare" i]');
    for (var f = 0; f < frames.length; f++) if (displayed(frames[f])) return true;
    return /abnormal usage environment|verify you are human|unusual activity|security check|one more step before you proceed/i.test(limitText() + '\n' + dialogText());
  }
  function signedOut() {
    if (/\/sign_in|\/sign_up/i.test(location.pathname)) return true;
    if (/accounts\.google\.com|login\.microsoftonline\.com|appleid\.apple\.com/i.test(location.hostname)) return true;
    return !composer() && /log in|sign in/i.test(pageText()) && /phone number|email address|password/i.test(pageText());
  }
  function usageLimited() {
    if (/usage limit reached|usage limit|quota resets|rate limit|too many requests|quota exceeded|out of (messages|credits)|daily limit|too frequently|messages too frequent/i.test(noticeText())) return true;
    var reply = shortAssistantNotice();
    return /usage limit reached|too many requests|quota exceeded|out of (messages|credits)|quota resets|too frequently|messages too frequent|rpd rate limit/i.test(reply);
  }
  function promptTooLong() {
    return /content is too long|please shorten it/i.test(noticeText());
  }
  function shortAssistantNotice() {
    var text = assistant();
    if (!text || text.length > 600) return '';
    if (/^\s*[\{\[]/.test(text)) return '';
    return text;
  }
  function composerChromeText() {
    var box = composer();
    if (!box) return '';
    var node = box.parentElement;
    var best = node;
    while (node && node !== document.body) {
      if (node.querySelector && (node.querySelector('.ds-message') || node.querySelector('.ds-virtual-list'))) break;
      best = node;
      node = node.parentElement;
    }
    if (!best) return '';
    var clone = best.cloneNode(true);
    var drop = clone.querySelectorAll('textarea, [contenteditable="true"]');
    for (var i = 0; i < drop.length; i++) drop[i].remove();
    return clone.innerText || '';
  }
  function noticeText() {
    var parts = [dialogText(), composerChromeText()];
    var nodes = document.querySelectorAll('[role="alert"], [role="status"], .ds-notification-container');
    for (var i = 0; i < nodes.length; i++) {
      if (displayed(nodes[i])) parts.push(nodes[i].innerText || '');
    }
    return parts.join('\n');
  }
  function limitText() {
    var clone = document.body ? document.body.cloneNode(true) : null;
    if (!clone) return noticeText();
    skipHidden(document.body, clone);
    var drop = clone.querySelectorAll('.ds-message, .ds-markdown, .ds-think-content, .ds-virtual-list, [data-message-author-role], [class*="user-message"], [class*="chat-message"], textarea, [contenteditable="true"], pre, code');
    for (var i = 0; i < drop.length; i++) drop[i].remove();
    return (clone.innerText || '') + '\n' + noticeText();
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
    return { ok: text.length > 0, prompt: userPrompt(), text: text, done: !stopButton() && !thinking(), why: text ? '' : 'no reply yet' };
  }
  return { snapshot: snapshot, insert: insert, clearComposer: clearComposer, clickSend: clickSend, clickStop: clickStop, newChat: newChat, readReply: readReply };
})();
true;

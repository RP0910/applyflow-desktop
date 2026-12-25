globalThis.__afDuck = (function () {
  function sleep(ms) { return new Promise(function (resolve) { setTimeout(resolve, ms); }); }
  function visible(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width >= 16 && r.height >= 16;
  }
  function composer() {
    var nodes = [
      document.querySelector('textarea[name="user-prompt"]'),
      document.querySelector('textarea[placeholder*="Ask" i]'),
      document.querySelector('textarea[placeholder*="Duck" i]'),
      document.querySelector('textarea[placeholder*="Message" i]'),
      document.querySelector('div[contenteditable="true"][role="textbox"]'),
      document.querySelector('div[contenteditable="true"]'),
      document.querySelector('textarea')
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
      if (/stop|attach|upload|voice|mic/i.test(label)) continue;
      if (/^send(\s+message)?$/i.test(label) || /send/i.test(b.getAttribute('data-testid') || '')) return b;
      if (b.type === 'submit') fallback = b;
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
    return /verify you are human|unusual activity|security check|one more step before you proceed/i.test(limitText());
  }
  function signedOut() {
    if (/accounts\.google\.com|login\.microsoftonline\.com|appleid\.apple\.com/i.test(location.hostname)) return true;
    return false;
  }
  function usageLimited() {
    return /rate limit|too many requests|quota exceeded|out of (messages|credits)|usage limit|you.?ve reached|try again later|daily limit/i.test(limitText());
  }
  function promptTooLong() {
    var err = document.querySelector('[data-testid="chat-input-error-messaging"]');
    var text = ((err && err.innerText) || '') + '\n' + limitText();
    return /please try a shorter message|message is too long/i.test(text);
  }
  function limitText() {
    var clone = document.body ? document.body.cloneNode(true) : null;
    if (!clone) return dialogText();
    var drop = clone.querySelectorAll('#user-message, [data-testid="user-message"], #ChatsList, [data-testid="ChatsList"], #duckai-sidebar, [data-testid="duckai-sidebar"], #duckai-chat-input, [data-testid="duckai-chat-input"], [data-testid*="assistant" i], [data-message-author-role], .assistant-message, [class*="assistant"], main, h1, textarea, [contenteditable="true"], pre, code');
    for (var i = 0; i < drop.length; i++) drop[i].remove();
    return (clone.innerText || '') + '\n' + dialogText();
  }
  function inChrome(el) {
    return !!(el && el.closest && el.closest('#user-message, [data-testid="user-message"], #ChatsList, [data-testid="ChatsList"], #duckai-sidebar, [data-testid="duckai-sidebar"], #duckai-chat-input, [data-testid="duckai-chat-input"]'));
  }
  function assistant() {
    var replies = document.querySelectorAll('main .whitespace-normal, main [class*="whitespace-normal"]');
    var last = '';
    for (var i = 0; i < replies.length; i++) {
      if (inChrome(replies[i])) continue;
      var text = (replies[i].innerText || '').trim();
      if (text) last = text;
    }
    if (last) return last;
    var selectors = [
      '[data-testid*="assistant" i]',
      '[data-message-author-role="assistant"]',
      '.assistant-message',
      '[class*="assistant"]',
      'article'
    ];
    for (var s = 0; s < selectors.length; s++) {
      var nodes = document.querySelectorAll(selectors[s]);
      for (var n = 0; n < nodes.length; n++) {
        if (inChrome(nodes[n])) continue;
        var named = (nodes[n].innerText || '').trim();
        if (named) last = named;
      }
      if (last) return last;
    }
    var blocks = document.querySelectorAll('main p, main li, main pre, main code');
    var joined = [];
    for (var j = 0; j < blocks.length; j++) {
      if (inChrome(blocks[j])) continue;
      var piece = (blocks[j].innerText || '').trim();
      if (!piece || /^All chats are private/i.test(piece)) continue;
      joined.push(piece);
    }
    return joined.join('\n').trim();
  }
  function userPrompt() {
    var message = document.querySelector('#user-message, [data-testid="user-message"]');
    if (message) return (message.innerText || '').replace(/^You said\s*/i, '').trim();
    var roles = document.querySelectorAll('[data-message-author-role="user"], [data-testid*="user" i]');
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
      model: 'duck.ai',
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
      if (/^new chat$/i.test(label) || /^new conversation$/i.test(label) || /^clear chat$/i.test(label)) {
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

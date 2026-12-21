// MagicweaveSocket.jslib: the browser WebSocket behind JsWebSocketAdapter. Apache-2.0.
// MwWsOpen(id, url, onOpen, onMessage, onClose), MwWsSend(id, text), MwWsClose(id, code, reason), MwWsAbort(id), MwWsReset().
// MwWsClose is the polite close: the browser's close event still comes and reaches C#. MwWsAbort and MwWsReset detach the
// handlers first, so a socket that the host has dropped (OnDestroy, a page calling unityInstance.Quit()) never calls into C#.
// `id` is the adapter's own number. The three callbacks are C# static [MonoPInvokeCallback] methods, called through
// emscripten's makeDynCall macro (never write the macro's triple braces in a comment: the preprocessor expands them
// there too and the build fails); each one only posts to the main-thread queue, so a frame that arrives while the tab is hidden waits
// there. Every string handed to C# is allocated here and freed here, as soon as the callback returns (C# copies it inside
// the call). No callback runs inside MwWsOpen/MwWsSend/MwWsClose: an event that is known at once is deferred a tick.
var MagicweaveSocketLibrary = {
  $mwSockets: { map: {} },

  MwWsOpen__deps: ['$mwSockets'],
  MwWsOpen: function (id, urlPtr, onOpen, onMessage, onClose) {
    var url = UTF8ToString(urlPtr);
    var ws;
    // Calls a C# callback. A string goes as (pointer, byte length); its memory is freed right after the call returns.
    function call(kind, code, str) {
      var ptr = 0, len = 0;
      try {
        if (typeof str === 'string' && str.length > 0) {
          len = lengthBytesUTF8(str);
          ptr = _malloc(len + 1);
          stringToUTF8(str, ptr, len + 1);
        }
        if (kind === 0) {{{ makeDynCall('vi', 'onOpen') }}}(id);
        else if (kind === 1) {{{ makeDynCall('viii', 'onMessage') }}}(id, ptr, len);
        else {{{ makeDynCall('viiii', 'onClose') }}}(id, code, ptr, len);
      } catch (e) {
        console.error('Magicweave socket callback threw: ' + e);
      } finally {
        if (ptr) _free(ptr);
      }
    }
    try {
      ws = new WebSocket(url);
    } catch (e) { // a malformed address, or a mixed-content block: a failed handshake
      setTimeout(function () { call(2, 1006, ''); }, 0);
      return;
    }
    mwSockets.map[id] = ws;
    ws.onopen = function () { call(0, 0, null); };
    ws.onmessage = function (ev) { if (typeof ev.data === 'string') call(1, 0, ev.data); };
    ws.onclose = function (ev) { // a failed handshake and a dropped link arrive here as code 1006; the reason is plain text
      delete mwSockets.map[id];
      call(2, ev.code, ev.reason || '');
    };
  },

  MwWsSend__deps: ['$mwSockets'],
  MwWsSend: function (id, textPtr) {
    var ws = mwSockets.map[id];
    if (!ws || ws.readyState !== 1) return 0;
    try { ws.send(UTF8ToString(textPtr)); return 1; } catch (e) { return 0; }
  },

  MwWsClose__deps: ['$mwSockets'],
  MwWsClose: function (id, code, reasonPtr) {
    var ws = mwSockets.map[id];
    if (!ws) return;
    try { ws.close(code, UTF8ToString(reasonPtr)); }
    catch (e) { try { ws.close(); } catch (e2) { /* already closing */ } } // a code the browser refuses, or a long reason
  },

  // The host is gone: detach the handlers (so nothing calls back into C#), forget the socket, close it.
  MwWsAbort__deps: ['$mwSockets'],
  MwWsAbort: function (id) {
    var ws = mwSockets.map[id];
    if (!ws) return;
    delete mwSockets.map[id];
    ws.onopen = ws.onmessage = ws.onclose = null;
    try { ws.close(1000, ''); } catch (e) { /* already closing */ }
  },

  // Every socket this page opened, aborted the same way (the statics-reset hook).
  MwWsReset__deps: ['$mwSockets'],
  MwWsReset: function () {
    var map = mwSockets.map;
    mwSockets.map = {};
    for (var id in map) {
      var ws = map[id];
      ws.onopen = ws.onmessage = ws.onclose = null;
      try { ws.close(1000, ''); } catch (e) { /* already closing */ }
    }
  }
};
mergeInto(LibraryManager.library, MagicweaveSocketLibrary);

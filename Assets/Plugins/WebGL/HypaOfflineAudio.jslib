mergeInto(LibraryManager.library, {
  HypaOfflineAudio_Invoke: function (requestId, methodPtr, payloadJsonPtr, gameObjectPtr, callbackMethodPtr) {
    var method = UTF8ToString(methodPtr);
    var payloadJson = UTF8ToString(payloadJsonPtr);
    var gameObject = UTF8ToString(gameObjectPtr);
    var callbackMethod = UTF8ToString(callbackMethodPtr);

    function reply(ok, result, error) {
      var msg = JSON.stringify({
        id: requestId,
        ok: ok,
        resultJson: result === undefined ? null : JSON.stringify(result),
        error: error ? String(error) : null
      });
      SendMessage(gameObject, callbackMethod, msg);
    }

    try {
      var bridge = (typeof globalThis !== "undefined" ? globalThis : window).HypaOfflineAudio;
      if (!bridge || typeof bridge[method] !== "function") {
        reply(false, null, "HypaOfflineAudio." + method + " is not available.");
        return;
      }
      var args = payloadJson ? JSON.parse(payloadJson) : {};
      Promise.resolve(bridge[method](args))
        .then(function (result) {
          reply(true, result, null);
        })
        .catch(function (err) {
          reply(false, null, err && err.message ? err.message : String(err));
        });
    } catch (err) {
      reply(false, null, err && err.message ? err.message : String(err));
    }
  }
});

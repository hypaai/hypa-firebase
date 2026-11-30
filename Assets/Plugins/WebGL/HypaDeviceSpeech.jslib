mergeInto(LibraryManager.library, {
  $HypaDeviceSpeechState: {
    callbackObject: "",
    recognizer: null,
    finished: false,
    statuses: {},

    getCtor: function () {
      if (typeof window === "undefined") return null;
      var ctor = window.SpeechRecognition;
      if (!ctor || typeof ctor.available !== "function") return null;
      return ctor;
    },

    notify: function (method, payload) {
      if (!HypaDeviceSpeechState.callbackObject) return;
      try {
        SendMessage(HypaDeviceSpeechState.callbackObject, method, payload || "");
      } catch (e) {
        // Ignore if Unity instance is tearing down.
      }
    },

    mapError: function (err) {
      switch (err) {
        case "no-speech":
        case "nomatch":
          return "no_match";
        case "language-not-supported":
          return "language_not_supported";
        case "language-unavailable":
        case "phrases-not-supported":
          return "language_unavailable";
        case "not-allowed":
        case "service-not-allowed":
          return "insufficient_permissions";
        case "audio-capture":
          return "audio_error";
        case "network":
          return "network_error";
        case "aborted":
          return "aborted";
        default:
          return err || "unknown";
      }
    }
  },

  HypaDeviceSpeech_Init__deps: ["$HypaDeviceSpeechState"],
  HypaDeviceSpeech_Init: function (callbackObjectPtr) {
    HypaDeviceSpeechState.callbackObject = UTF8ToString(callbackObjectPtr);
  },

  HypaDeviceSpeech_IsAvailable__deps: ["$HypaDeviceSpeechState"],
  HypaDeviceSpeech_IsAvailable: function () {
    return HypaDeviceSpeechState.getCtor() ? 1 : 0;
  },

  HypaDeviceSpeech_SupportsLanguage__deps: ["$HypaDeviceSpeechState"],
  HypaDeviceSpeech_SupportsLanguage: function (localePtr) {
    var locale = (UTF8ToString(localePtr) || "").trim();
    if (!locale) return 0;
    return HypaDeviceSpeechState.statuses[locale] === "available" ? 1 : 0;
  },

  HypaDeviceSpeech_WarmLanguage__deps: ["$HypaDeviceSpeechState"],
  HypaDeviceSpeech_WarmLanguage: function (localePtr, installIfDownloadable) {
    var ctor = HypaDeviceSpeechState.getCtor();
    var locale = (UTF8ToString(localePtr) || "").trim();
    if (!ctor || !locale) return;

    Promise.resolve()
      .then(function () {
        return ctor.available({ langs: [locale], processLocally: true });
      })
      .then(function (status) {
        var norm = typeof status === "string" ? status : "unavailable";
        HypaDeviceSpeechState.statuses[locale] = norm;
        console.log("Hypa Speech: " + locale + " local status = " + norm);
        HypaDeviceSpeechState.notify("OnSpeechLocaleStatus", locale + "|" + norm);

        if (installIfDownloadable && norm === "downloadable" && typeof ctor.install === "function") {
          HypaDeviceSpeechState.statuses[locale] = "downloading";
          HypaDeviceSpeechState.notify("OnSpeechLocaleStatus", locale + "|downloading");
          return ctor.install({ langs: [locale], processLocally: true }).then(function (ok) {
            var next = ok ? "available" : "unavailable";
            HypaDeviceSpeechState.statuses[locale] = next;
            console.log("Hypa Speech: " + locale + " install -> " + next);
            HypaDeviceSpeechState.notify("OnSpeechLocaleStatus", locale + "|" + next);
          });
        }
      })
      .catch(function () {
        // Keep previous cached status or mark unavailable on error.
        if (!HypaDeviceSpeechState.statuses[locale]) {
          HypaDeviceSpeechState.statuses[locale] = "unavailable";
        }
      });
  },

  HypaDeviceSpeech_Start__deps: ["$HypaDeviceSpeechState"],
  HypaDeviceSpeech_Start: function (callbackObjectPtr, localePtr) {
    var goName = UTF8ToString(callbackObjectPtr);
    var locale = (UTF8ToString(localePtr) || "").trim();
    HypaDeviceSpeechState.callbackObject = goName;

    var ctor = HypaDeviceSpeechState.getCtor();
    if (!ctor) {
      HypaDeviceSpeechState.notify("OnSpeechError", "unavailable");
      return;
    }
    if (!locale || HypaDeviceSpeechState.statuses[locale] !== "available") {
      HypaDeviceSpeechState.notify("OnSpeechError", "language_unavailable");
      return;
    }

    if (HypaDeviceSpeechState.recognizer) {
      var prev = HypaDeviceSpeechState.recognizer;
      HypaDeviceSpeechState.recognizer = null;
      try { prev.abort(); } catch (e) {}
    }

    try {
      var rec = new ctor();
      rec.lang = locale;
      rec.processLocally = true;
      rec.interimResults = true;
      rec.continuous = false;
      rec.maxAlternatives = 1;

      HypaDeviceSpeechState.recognizer = rec;
      var recFinished = false;
      var lastFinal = "";
      var lastInterim = "";
      var audioEndTimer = null;

      function clearAudioEndTimer() {
        if (audioEndTimer !== null) {
          clearTimeout(audioEndTimer);
          audioEndTimer = null;
        }
      }

      rec.onstart = function () {
        if (recFinished || HypaDeviceSpeechState.recognizer !== rec) return;
        console.log("Hypa Speech: started local recognition (" + locale + ")");
      };

      rec.onspeechstart = function () {
        if (recFinished || HypaDeviceSpeechState.recognizer !== rec) return;
        clearAudioEndTimer();
        HypaDeviceSpeechState.notify("OnSpeechLevel", "0.55");
      };

      rec.onspeechend = function () {
        if (recFinished || HypaDeviceSpeechState.recognizer !== rec) return;
        HypaDeviceSpeechState.notify("OnSpeechLevel", "0");
      };

      // Watchdog for Chrome SODA hangs where audioend fires without ever dispatching onresult or onend.
      rec.onaudioend = function () {
        if (recFinished || HypaDeviceSpeechState.recognizer !== rec) return;
        clearAudioEndTimer();
        audioEndTimer = setTimeout(function () {
          audioEndTimer = null;
          if (recFinished || HypaDeviceSpeechState.recognizer !== rec) return;
          recFinished = true;
          HypaDeviceSpeechState.recognizer = null;
          try { rec.abort(); } catch (e) {}
          var transcript = (lastFinal || lastInterim || "").trim();
          HypaDeviceSpeechState.notify("OnSpeechLevel", "0");
          if (transcript) {
            console.warn("Hypa Speech: audioend watchdog returning partial transcript len=" + transcript.length);
            HypaDeviceSpeechState.notify("OnSpeechFinal", transcript);
          } else {
            console.warn("Hypa Speech: audioend watchdog triggered (no result/end from browser SODA)");
            HypaDeviceSpeechState.notify("OnSpeechError", "no_result_timeout");
          }
        }, 2500);
      };

      rec.onresult = function (event) {
        if (recFinished || HypaDeviceSpeechState.recognizer !== rec || !event || !event.results) return;
        clearAudioEndTimer();
        var interim = "";
        var finalText = "";
        for (var i = 0; i < event.results.length; i++) {
          var res = event.results[i];
          if (!res || !res[0]) continue;
          var t = (res[0].transcript || "").trim();
          if (!t) continue;
          if (res.isFinal) {
            finalText = finalText ? finalText + " " + t : t;
          } else {
            interim = interim ? interim + " " + t : t;
          }
        }
        if (finalText) {
          lastFinal = finalText;
          lastInterim = "";
          HypaDeviceSpeechState.notify("OnSpeechLevel", "0.65");
          HypaDeviceSpeechState.notify("OnSpeechPartial", finalText);
        } else if (interim) {
          lastInterim = interim;
          HypaDeviceSpeechState.notify("OnSpeechLevel", "0.5");
          HypaDeviceSpeechState.notify("OnSpeechPartial", interim);
        }
      };

      rec.onerror = function (event) {
        clearAudioEndTimer();
        if (recFinished || HypaDeviceSpeechState.recognizer !== rec) return;
        recFinished = true;
        HypaDeviceSpeechState.recognizer = null;
        var code = HypaDeviceSpeechState.mapError(event && event.error);
        console.warn("Hypa Speech: error (" + (event && event.error) + " -> " + code + ")");
        HypaDeviceSpeechState.notify("OnSpeechLevel", "0");
        HypaDeviceSpeechState.notify("OnSpeechError", code);
      };

      rec.onend = function () {
        clearAudioEndTimer();
        if (recFinished || HypaDeviceSpeechState.recognizer !== rec) return;
        recFinished = true;
        HypaDeviceSpeechState.recognizer = null;
        var transcript = (lastFinal || lastInterim || "").trim();
        console.log("Hypa Speech: ended, transcript len=" + transcript.length);
        HypaDeviceSpeechState.notify("OnSpeechLevel", "0");
        HypaDeviceSpeechState.notify("OnSpeechFinal", transcript);
      };

      rec.start();
    } catch (e) {
      HypaDeviceSpeechState.recognizer = null;
      HypaDeviceSpeechState.notify("OnSpeechError", "start_failed");
    }
  },

  HypaDeviceSpeech_Stop__deps: ["$HypaDeviceSpeechState"],
  HypaDeviceSpeech_Stop: function () {
    if (HypaDeviceSpeechState.recognizer) {
      try { HypaDeviceSpeechState.recognizer.stop(); } catch (e) {}
    }
  },

  HypaDeviceSpeech_Cancel__deps: ["$HypaDeviceSpeechState"],
  HypaDeviceSpeech_Cancel: function () {
    if (HypaDeviceSpeechState.recognizer) {
      var prev = HypaDeviceSpeechState.recognizer;
      HypaDeviceSpeechState.recognizer = null;
      try { prev.abort(); } catch (e) {}
    }
  }
});

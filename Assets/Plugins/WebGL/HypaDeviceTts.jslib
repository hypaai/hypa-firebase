var HypaDeviceTtsLibrary = {
    $HypaDeviceTtsState: {
        callbackObject: "",
        currentUtterance: null,
        speakTimer: null,

        pickVoice: function (targetLocale) {
            if (typeof window === "undefined") return null;
            var synth = window.speechSynthesis;
            if (!synth || typeof synth.getVoices !== "function") return null;
            if (!targetLocale || !targetLocale.trim()) return null;

            var voices = synth.getVoices() || [];
            if (!voices.length) return null;

            var normalized = targetLocale.trim().toLowerCase().replace("_", "-");
            var primary = normalized.split("-")[0];
            if (!primary) return null;

            // Explicitly prefer localService === true so Chrome never stalls waiting for a cloud Google voice while offline.
            var localVoices = [];
            for (var i = 0; i < voices.length; i++) {
                if (voices[i] && voices[i].localService === true) {
                    localVoices.push(voices[i]);
                }
            }

            var findIn = function (list, exact, prefix) {
                for (var j = 0; j < list.length; j++) {
                    var lang = (list[j].lang || "").toLowerCase().replace("_", "-");
                    if (lang === exact) return list[j];
                }
                for (var k = 0; k < list.length; k++) {
                    var lang2 = (list[k].lang || "").toLowerCase().replace("_", "-");
                    if (lang2 === prefix || lang2.indexOf(prefix + "-") === 0) return list[k];
                }
                return null;
            };

            // Strict same-language match: never fall back to en-US or an unrelated voice.
            if (localVoices.length > 0) {
                var localMatch = findIn(localVoices, normalized, primary);
                if (localMatch) return localMatch;
            }

            return findIn(voices, normalized, primary);
        },

        notify: function (method, payload) {
            if (!HypaDeviceTtsState.callbackObject) return;
            try {
                SendMessage(HypaDeviceTtsState.callbackObject, method, payload || "");
            } catch (e) {
                // Ignore if Unity instance is tearing down.
            }
        }
    },

    HypaDeviceTts_Init: function (callbackObjectPtr) {
        HypaDeviceTtsState.callbackObject = UTF8ToString(callbackObjectPtr);
        if (typeof window !== "undefined" && window.speechSynthesis && typeof window.speechSynthesis.getVoices === "function") {
            // Prime voice list asynchronously (Chrome populates voices after first getVoices() call).
            window.speechSynthesis.getVoices();
        }
    },

    HypaDeviceTts_IsAvailable: function () {
        if (typeof window === "undefined") return 0;
        if (!("speechSynthesis" in window) || typeof SpeechSynthesisUtterance === "undefined") return 0;
        return 1;
    },

    HypaDeviceTts_SupportsLanguage: function (localePtr) {
        if (typeof window === "undefined" || !("speechSynthesis" in window) || typeof SpeechSynthesisUtterance === "undefined") {
            return 0;
        }
        var locale = UTF8ToString(localePtr);
        return HypaDeviceTtsState.pickVoice(locale) !== null ? 1 : 0;
    },

    HypaDeviceTts_Speak: function (utteranceIdPtr, textPtr, localePtr) {
        if (typeof window === "undefined" || !("speechSynthesis" in window) || typeof SpeechSynthesisUtterance === "undefined") {
            return 0;
        }
        var id = UTF8ToString(utteranceIdPtr);
        var text = UTF8ToString(textPtr);
        var locale = UTF8ToString(localePtr);
        if (!text || !text.trim() || !locale || !locale.trim()) return 0;

        // Strict same-language gate: refuse to speak if no matching voice exists for this language.
        var voice = HypaDeviceTtsState.pickVoice(locale);
        if (!voice) return 0;

        try {
            var synth = window.speechSynthesis;
            if (HypaDeviceTtsState.speakTimer !== null) {
                clearTimeout(HypaDeviceTtsState.speakTimer);
                HypaDeviceTtsState.speakTimer = null;
            }
            var needCancel = Boolean(synth.speaking || synth.pending);
            if (needCancel) {
                synth.cancel();
            }
            if (synth.paused && typeof synth.resume === "function") {
                try { synth.resume(); } catch (e) {}
            }

            var utterance = new SpeechSynthesisUtterance(text);
            utterance.voice = voice;
            utterance.lang = voice.lang || locale;

            utterance.onstart = function () {
                if (HypaDeviceTtsState.currentUtterance !== utterance) return;
                HypaDeviceTtsState.notify("OnTtsStart", id);
            };
            utterance.onend = function () {
                if (HypaDeviceTtsState.currentUtterance !== utterance) return;
                HypaDeviceTtsState.currentUtterance = null;
                HypaDeviceTtsState.notify("OnTtsDone", id);
            };
            utterance.onerror = function (event) {
                if (HypaDeviceTtsState.currentUtterance !== utterance) return;
                HypaDeviceTtsState.currentUtterance = null;
                var reason = (event && event.error) ? String(event.error) : "error";
                console.warn("Hypa DeviceTts: utterance error (" + reason + ") voice=" + (voice.name || ""));
                HypaDeviceTtsState.notify("OnTtsError", id + "|" + reason);
            };

            // Retain a reference until end/error so Chrome does not GC the utterance before onend fires.
            HypaDeviceTtsState.currentUtterance = utterance;
            var startSpeak = function () {
                if (HypaDeviceTtsState.currentUtterance !== utterance) return;
                try {
                    if (synth.paused && typeof synth.resume === "function") synth.resume();
                    synth.speak(utterance);
                } catch (err) {
                    HypaDeviceTtsState.currentUtterance = null;
                    HypaDeviceTtsState.notify("OnTtsError", id + "|speak_failed");
                }
            };
            // On Windows Chrome, calling speak() synchronously right after cancel() can silently drop the new utterance.
            if (needCancel) {
                HypaDeviceTtsState.speakTimer = setTimeout(function () {
                    HypaDeviceTtsState.speakTimer = null;
                    startSpeak();
                }, 30);
            } else {
                startSpeak();
            }
            return 1;
        } catch (e) {
            return 0;
        }
    },

    HypaDeviceTts_Stop: function () {
        if (HypaDeviceTtsState.speakTimer !== null) {
            clearTimeout(HypaDeviceTtsState.speakTimer);
            HypaDeviceTtsState.speakTimer = null;
        }
        HypaDeviceTtsState.currentUtterance = null;
        if (typeof window !== "undefined" && window.speechSynthesis) {
            try {
                window.speechSynthesis.cancel();
            } catch (e) {
                // Ignore cancellation errors.
            }
        }
    }
};

autoAddDeps(HypaDeviceTtsLibrary, "$HypaDeviceTtsState");
mergeInto(LibraryManager.library, HypaDeviceTtsLibrary);

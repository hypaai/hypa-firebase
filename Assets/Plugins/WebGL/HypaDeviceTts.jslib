var HypaDeviceTtsLibrary = {
    $HypaDeviceTtsState: {
        callbackObject: "",
        currentUtterance: null,

        pickVoice: function (targetLocale) {
            var synth = window.speechSynthesis;
            if (!synth || typeof synth.getVoices !== "function") return null;
            var voices = synth.getVoices() || [];
            if (!voices.length) return null;

            var normalized = (targetLocale || "en-US").toLowerCase();
            var primary = normalized.split("-")[0];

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

            if (localVoices.length > 0) {
                var localMatch = findIn(localVoices, normalized, primary);
                if (localMatch) return localMatch;
                var localEn = findIn(localVoices, "en-us", "en");
                if (localEn) return localEn;
                return localVoices[0];
            }

            var anyMatch = findIn(voices, normalized, primary);
            if (anyMatch) return anyMatch;
            return findIn(voices, "en-us", "en");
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

    HypaDeviceTts_Speak: function (utteranceIdPtr, textPtr, localePtr) {
        if (typeof window === "undefined" || !("speechSynthesis" in window) || typeof SpeechSynthesisUtterance === "undefined") {
            return 0;
        }
        var id = UTF8ToString(utteranceIdPtr);
        var text = UTF8ToString(textPtr);
        var locale = UTF8ToString(localePtr) || "en-US";
        if (!text || !text.trim()) return 0;

        try {
            var synth = window.speechSynthesis;
            synth.cancel();

            var utterance = new SpeechSynthesisUtterance(text);
            utterance.lang = locale;

            var voice = HypaDeviceTtsState.pickVoice(locale);
            if (voice) {
                utterance.voice = voice;
                if (voice.lang) utterance.lang = voice.lang;
            }

            utterance.onstart = function () {
                HypaDeviceTtsState.notify("OnTtsStart", id);
            };
            utterance.onend = function () {
                if (HypaDeviceTtsState.currentUtterance === utterance) {
                    HypaDeviceTtsState.currentUtterance = null;
                }
                HypaDeviceTtsState.notify("OnTtsDone", id);
            };
            utterance.onerror = function (event) {
                if (HypaDeviceTtsState.currentUtterance === utterance) {
                    HypaDeviceTtsState.currentUtterance = null;
                }
                var reason = (event && event.error) ? String(event.error) : "error";
                HypaDeviceTtsState.notify("OnTtsError", id + "|" + reason);
            };

            // Retain a reference until end/error so Chrome does not GC the utterance before onend fires.
            HypaDeviceTtsState.currentUtterance = utterance;
            synth.speak(utterance);
            return 1;
        } catch (e) {
            return 0;
        }
    },

    HypaDeviceTts_Stop: function () {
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

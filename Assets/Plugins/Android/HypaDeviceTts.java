package ai.hypa.offline;

import android.content.Context;
import android.speech.tts.TextToSpeech;
import android.speech.tts.UtteranceProgressListener;

import com.unity3d.player.UnityPlayer;

import java.util.List;
import java.util.Locale;

/**
 * Android on-device TextToSpeech bridge for offline answer speech (HYP-207).
 * Gracefully reports unavailable when no TTS engine is installed (e.g. Meta Quest Horizon OS).
 */
public final class HypaDeviceTts {
    private static final Object LOCK = new Object();
    private static TextToSpeech tts;
    private static volatile boolean available;
    private static volatile String callbackObject;

    private HypaDeviceTts() {}

    public static void init(Context context, String unityCallbackObject) {
        synchronized (LOCK) {
            callbackObject = unityCallbackObject;
            if (tts != null) {
                notifyUnity("OnTtsReady", available ? "1" : "0");
                return;
            }
            if (context == null) {
                available = false;
                notifyUnity("OnTtsReady", "0");
                return;
            }
            try {
                final Context appContext = context.getApplicationContext();
                tts = new TextToSpeech(appContext, new TextToSpeech.OnInitListener() {
                    @Override
                    public void onInit(int status) {
                        boolean ok = false;
                        synchronized (LOCK) {
                            if (status == TextToSpeech.SUCCESS && tts != null) {
                                try {
                                    List<TextToSpeech.EngineInfo> engines = tts.getEngines();
                                    boolean hasEngine = engines != null && !engines.isEmpty();
                                    int langStatus = tts.setLanguage(Locale.US);
                                    boolean langOk = langStatus != TextToSpeech.LANG_MISSING_DATA
                                            && langStatus != TextToSpeech.LANG_NOT_SUPPORTED;
                                    ok = hasEngine || langOk;
                                    if (ok) {
                                        tts.setOnUtteranceProgressListener(new UtteranceProgressListener() {
                                            @Override
                                            public void onStart(String utteranceId) {
                                                notifyUnity("OnTtsStart", utteranceId != null ? utteranceId : "");
                                            }

                                            @Override
                                            public void onDone(String utteranceId) {
                                                notifyUnity("OnTtsDone", utteranceId != null ? utteranceId : "");
                                            }

                                            @Override
                                            @Deprecated
                                            public void onError(String utteranceId) {
                                                notifyUnity("OnTtsError", (utteranceId != null ? utteranceId : "") + "|error");
                                            }

                                            @Override
                                            public void onError(String utteranceId, int errorCode) {
                                                notifyUnity("OnTtsError", (utteranceId != null ? utteranceId : "") + "|" + errorCode);
                                            }
                                        });
                                    }
                                } catch (Throwable ignored) {
                                    ok = false;
                                }
                            }
                            available = ok;
                        }
                        notifyUnity("OnTtsReady", ok ? "1" : "0");
                    }
                });
            } catch (Throwable ignored) {
                available = false;
                tts = null;
                notifyUnity("OnTtsReady", "0");
            }
        }
    }

    public static boolean isAvailable() {
        return available && tts != null;
    }

    public static boolean supportsLanguage(String bcp47Locale) {
        synchronized (LOCK) {
            if (!available || tts == null || bcp47Locale == null || bcp47Locale.trim().isEmpty()) {
                return false;
            }
            try {
                Locale target = Locale.forLanguageTag(bcp47Locale.trim());
                if (target.getLanguage() == null || target.getLanguage().isEmpty()) {
                    return false;
                }
                return tts.isLanguageAvailable(target) >= TextToSpeech.LANG_AVAILABLE;
            } catch (Throwable ignored) {
                return false;
            }
        }
    }

    public static boolean speak(String utteranceId, String text, String bcp47Locale) {
        synchronized (LOCK) {
            if (!available || tts == null || text == null || text.trim().isEmpty()
                    || bcp47Locale == null || bcp47Locale.trim().isEmpty()) {
                return false;
            }
            try {
                Locale target = Locale.forLanguageTag(bcp47Locale.trim());
                if (target.getLanguage() == null || target.getLanguage().isEmpty()) {
                    return false;
                }
                if (tts.isLanguageAvailable(target) < TextToSpeech.LANG_AVAILABLE) {
                    return false;
                }
                int res = tts.setLanguage(target);
                if (res < TextToSpeech.LANG_AVAILABLE) {
                    return false;
                }
                int code = tts.speak(text, TextToSpeech.QUEUE_FLUSH, null, utteranceId != null ? utteranceId : "");
                return code == TextToSpeech.SUCCESS;
            } catch (Throwable ignored) {
                return false;
            }
        }
    }

    public static void stop() {
        synchronized (LOCK) {
            if (tts == null) return;
            try {
                tts.stop();
            } catch (Throwable ignored) {
            }
        }
    }

    public static void shutdown() {
        synchronized (LOCK) {
            available = false;
            if (tts != null) {
                try {
                    tts.stop();
                    tts.shutdown();
                } catch (Throwable ignored) {
                }
                tts = null;
            }
        }
    }

    private static void notifyUnity(String method, String payload) {
        String obj = callbackObject;
        if (obj == null || obj.isEmpty()) return;
        try {
            UnityPlayer.UnitySendMessage(obj, method, payload != null ? payload : "");
        } catch (Throwable ignored) {
        }
    }
}

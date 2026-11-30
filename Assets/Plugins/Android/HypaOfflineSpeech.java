package ai.hypa.offline;

import android.app.Activity;
import android.content.Context;
import android.content.Intent;
import android.os.Build;
import android.os.Bundle;
import android.speech.RecognitionListener;
import android.speech.RecognizerIntent;
import android.speech.SpeechRecognizer;

import com.unity3d.player.UnityPlayer;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.Locale;
import java.util.Set;

/**
 * Android on-device speech recognition bridge for Hypa offline Q&A.
 * Uses android.speech.SpeechRecognizer on the UI thread with EXTRA_PREFER_OFFLINE = true.
 * Guarded so devices without a RecognitionService (such as Meta Quest) safely report unavailable,
 * and strictly same-language (never substitutes en-US for unsupported African locales).
 */
public final class HypaOfflineSpeech {
    private static final Set<String> OFFLINE_SUPPORTED_PRIMARY_LANGS =
            new HashSet<>(Arrays.asList("en", "fr", "es"));
    private static SpeechRecognizer sRecognizer;
    private static String sGameObjectName;

    private HypaOfflineSpeech() {}

    private static boolean hasRecognizer(Context context) {
        if (context == null) return false;
        if (Build.VERSION.SDK_INT >= 31 && SpeechRecognizer.isOnDeviceRecognitionAvailable(context)) {
            return true;
        }
        return SpeechRecognizer.isRecognitionAvailable(context);
    }

    public static boolean isAvailable() {
        try {
            Activity activity = UnityPlayer.currentActivity;
            if (activity == null) {
                return false;
            }
            return hasRecognizer(activity.getApplicationContext());
        } catch (Throwable t) {
            return false;
        }
    }

    /**
     * Checks whether on-device speech recognition is available for the requested BCP-47 locale.
     * Never silently substitutes en-US for unsupported African locales (ha, ig, yo, pcm).
     */
    public static boolean supportsLanguage(String localeTag) {
        if (localeTag == null || localeTag.trim().isEmpty()) {
            return false;
        }
        try {
            Activity activity = UnityPlayer.currentActivity;
            if (activity == null) {
                return false;
            }
            Context context = activity.getApplicationContext();
            if (context == null) {
                return false;
            }
            if (Build.VERSION.SDK_INT >= 31) {
                if (!SpeechRecognizer.isOnDeviceRecognitionAvailable(context)) {
                    return false;
                }
            } else if (!SpeechRecognizer.isRecognitionAvailable(context)) {
                return false;
            }
            String trimmed = localeTag.trim();
            Locale target = Locale.forLanguageTag(trimmed);
            String lang = target.getLanguage();
            if (lang == null || lang.isEmpty() || "und".equalsIgnoreCase(lang)) {
                return false;
            }
            String primary = lang.toLowerCase(Locale.ROOT);
            if (!OFFLINE_SUPPORTED_PRIMARY_LANGS.contains(primary)) {
                return false;
            }
            for (Locale available : Locale.getAvailableLocales()) {
                if (primary.equalsIgnoreCase(available.getLanguage())) {
                    return true;
                }
            }
            return false;
        } catch (Throwable t) {
            return false;
        }
    }

    public static void startListening(final String gameObjectName, final String bcp47Locale) {
        final Activity activity = UnityPlayer.currentActivity;
        if (activity == null) {
            send(gameObjectName, "OnSpeechError", "no_activity");
            return;
        }
        if (bcp47Locale == null || bcp47Locale.trim().isEmpty()) {
            send(gameObjectName, "OnSpeechError", "language_unavailable");
            return;
        }
        final String locale = bcp47Locale.trim();

        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                try {
                    Context context = activity.getApplicationContext();
                    if (!hasRecognizer(context)) {
                        send(gameObjectName, "OnSpeechError", "unavailable");
                        return;
                    }
                    if (!supportsLanguage(locale)) {
                        send(gameObjectName, "OnSpeechError", "language_unavailable");
                        return;
                    }

                    destroyInternal();
                    sGameObjectName = gameObjectName;
                    if (Build.VERSION.SDK_INT >= 31 && SpeechRecognizer.isOnDeviceRecognitionAvailable(context)) {
                        sRecognizer = SpeechRecognizer.createOnDeviceSpeechRecognizer(context);
                    } else {
                        sRecognizer = SpeechRecognizer.createSpeechRecognizer(context);
                    }
                    if (sRecognizer == null) {
                        send(gameObjectName, "OnSpeechError", "unavailable");
                        return;
                    }

                    sRecognizer.setRecognitionListener(new Listener(gameObjectName));

                    Intent intent = new Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH);
                    intent.putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM);
                    intent.putExtra(RecognizerIntent.EXTRA_PREFER_OFFLINE, true);
                    intent.putExtra(RecognizerIntent.EXTRA_PARTIAL_RESULTS, true);
                    intent.putExtra(RecognizerIntent.EXTRA_LANGUAGE, locale);
                    intent.putExtra(RecognizerIntent.EXTRA_LANGUAGE_PREFERENCE, locale);
                    intent.putExtra(RecognizerIntent.EXTRA_ONLY_RETURN_LANGUAGE_PREFERENCE, true);
                    intent.putExtra(RecognizerIntent.EXTRA_MAX_RESULTS, 1);

                    sRecognizer.startListening(intent);
                } catch (Throwable t) {
                    destroyInternal();
                    send(gameObjectName, "OnSpeechError", "start_failed");
                }
            }
        });
    }

    public static void stopListening() {
        final Activity activity = UnityPlayer.currentActivity;
        if (activity == null) {
            return;
        }
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                try {
                    if (sRecognizer != null) {
                        sRecognizer.stopListening();
                    }
                } catch (Throwable ignored) {
                }
            }
        });
    }

    public static void cancel() {
        final Activity activity = UnityPlayer.currentActivity;
        if (activity == null) {
            return;
        }
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                destroyInternal();
            }
        });
    }

    private static void destroyInternal() {
        if (sRecognizer != null) {
            try {
                sRecognizer.cancel();
            } catch (Throwable ignored) {
            }
            try {
                sRecognizer.destroy();
            } catch (Throwable ignored) {
            }
            sRecognizer = null;
        }
    }

    private static void send(String gameObjectName, String method, String payload) {
        if (gameObjectName == null || gameObjectName.isEmpty()) {
            return;
        }
        try {
            UnityPlayer.UnitySendMessage(gameObjectName, method, payload == null ? "" : payload);
        } catch (Throwable ignored) {
        }
    }

    private static String mapError(int error) {
        switch (error) {
            case SpeechRecognizer.ERROR_NETWORK_TIMEOUT:
                return "network_timeout";
            case SpeechRecognizer.ERROR_NETWORK:
                return "network_error";
            case SpeechRecognizer.ERROR_AUDIO:
                return "audio_error";
            case SpeechRecognizer.ERROR_SERVER:
                return "server_error";
            case SpeechRecognizer.ERROR_CLIENT:
                return "client_error";
            case SpeechRecognizer.ERROR_SPEECH_TIMEOUT:
                return "speech_timeout";
            case SpeechRecognizer.ERROR_NO_MATCH:
                return "no_match";
            case SpeechRecognizer.ERROR_RECOGNIZER_BUSY:
                return "recognizer_busy";
            case SpeechRecognizer.ERROR_INSUFFICIENT_PERMISSIONS:
                return "insufficient_permissions";
            case 12: // SpeechRecognizer.ERROR_LANGUAGE_NOT_SUPPORTED (API 31+)
                return "language_not_supported";
            case 13: // SpeechRecognizer.ERROR_LANGUAGE_UNAVAILABLE (API 31+)
                return "language_unavailable";
            default:
                return "error_" + error;
        }
    }

    private static final class Listener implements RecognitionListener {
        private final String gameObjectName;
        private boolean finished;

        Listener(String gameObjectName) {
            this.gameObjectName = gameObjectName;
        }

        @Override
        public void onReadyForSpeech(Bundle params) {}

        @Override
        public void onBeginningOfSpeech() {}

        @Override
        public void onRmsChanged(float rmsdB) {
            if (finished) return;
            // Android typically reports rmsdB in roughly [-2, 10]. Normalize to [0, 1].
            float norm = (rmsdB + 2.0f) / 12.0f;
            if (norm < 0.0f) norm = 0.0f;
            if (norm > 1.0f) norm = 1.0f;
            send(gameObjectName, "OnSpeechLevel", String.format(Locale.US, "%.3f", norm));
        }

        @Override
        public void onBufferReceived(byte[] buffer) {}

        @Override
        public void onEndOfSpeech() {}

        @Override
        public void onError(int error) {
            if (finished) return;
            finished = true;
            destroyInternal();
            send(gameObjectName, "OnSpeechError", mapError(error));
        }

        @Override
        public void onResults(Bundle results) {
            if (finished) return;
            finished = true;
            String transcript = "";
            if (results != null) {
                ArrayList<String> matches = results.getStringArrayList(SpeechRecognizer.RESULTS_RECOGNITION);
                if (matches != null && !matches.isEmpty() && matches.get(0) != null) {
                    transcript = matches.get(0).trim();
                }
            }
            destroyInternal();
            send(gameObjectName, "OnSpeechFinal", transcript);
        }

        @Override
        public void onPartialResults(Bundle partialResults) {
            if (finished || partialResults == null) return;
            ArrayList<String> matches = partialResults.getStringArrayList(SpeechRecognizer.RESULTS_RECOGNITION);
            if (matches != null && !matches.isEmpty()) {
                String text = matches.get(0);
                if (text != null && !text.trim().isEmpty()) {
                    send(gameObjectName, "OnSpeechPartial", text.trim());
                }
            }
        }

        @Override
        public void onEvent(int eventType, Bundle params) {}
    }
}

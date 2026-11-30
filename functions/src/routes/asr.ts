import { MAX_ASR_BASE64_CHARS, MAX_ASR_BYTES, MAX_ASR_SECONDS } from "../config";
import { badRequest, tooLarge } from "../api/errors";
import {
  GEMINI_ASR_TIERS,
  GEMINI_FLASH_ASR,
  GEMINI_FLASH_LITE_ASR,
  isGeminiAsrLanguageSupported,
  type GeminiAsrTier,
} from "../api/geminiAsr";
import type { Route } from "../api/types";
import { audioSeconds } from "../utils/audio";
import { optional, required } from "../utils/validate";

function selectGeminiAsrTiers(requestedModel?: string): { tiers: readonly GeminiAsrTier[]; hypaModel?: string } {
  const trimmed = requestedModel?.trim();
  if (!trimmed || trimmed.toLowerCase() === "auto") {
    return { tiers: GEMINI_ASR_TIERS, hypaModel: trimmed };
  }
  const lower = trimmed.toLowerCase();
  if (lower === GEMINI_FLASH_LITE_ASR || lower === `google/${GEMINI_FLASH_LITE_ASR}`) {
    return { tiers: GEMINI_ASR_TIERS, hypaModel: undefined };
  }
  if (lower === GEMINI_FLASH_ASR || lower === `google/${GEMINI_FLASH_ASR}`) {
    return { tiers: GEMINI_ASR_TIERS.slice(1), hypaModel: undefined };
  }
  // Explicit non-Gemini model (e.g. hypa/..., openai/..., whisper): respect it directly in Tier 3 (Hypa).
  return { tiers: [], hypaModel: trimmed };
}

/** Speech to text. Up to 30 s / 1 MiB of base64 audio; charged by the recording's length. */
export const asr: Route = async (body, hypa, ctx) => {
  const audio = required(body, body.audio === undefined ? "audioBase64" : "audio", MAX_ASR_BASE64_CHARS);
  const mime = optional(body, "mime", 128);
  if (mime && !/^audio\//i.test(mime)) throw badRequest("'mime' must be an audio MIME type.");
  const language = optional(body, "sourceLang", 64) ?? optional(body, "language", 64);
  const model = optional(body, "model", 200);
  const sourceLang = language?.toLowerCase() === "auto" ? undefined : language;
  const declared = body.durationSeconds;
  if (declared !== undefined && (typeof declared !== "number" || !Number.isFinite(declared) || declared < 0)) {
    throw badRequest("'durationSeconds' must be a non-negative number.");
  }
  const buf = Buffer.from(audio, "base64");
  if (buf.length === 0 || buf.toString("base64") !== audio)
    throw badRequest("'audioBase64' is not valid base64 audio.");
  if (buf.length > MAX_ASR_BYTES) throw tooLarge("The recording is too large (max about 30 seconds).");
  if (typeof declared === "number" && declared > MAX_ASR_SECONDS) throw tooLarge("The declared recording is too long.");
  const seconds = await audioSeconds(buf);
  if (seconds > MAX_ASR_SECONDS) throw tooLarge(`The recording is too long (max ${MAX_ASR_SECONDS} seconds).`);
  return {
    cost: { requests: 1, seconds },
    run: async () => {
      const { tiers, hypaModel } = selectGeminiAsrTiers(model);
      const geminiAllowed = !sourceLang || isGeminiAsrLanguageSupported(sourceLang);

      // Tiers 1 -> 2: Vertex AI Gemini ASR (when configured and language is supported; skips Pidgin).
      if (ctx?.geminiAsr && tiers.length > 0 && geminiAllowed) {
        for (const tier of tiers) {
          try {
            const res = await ctx.geminiAsr.transcribe({
              audioBase64: audio,
              mime,
              language: sourceLang,
              model: tier.model,
              timeoutMs: tier.timeoutMs,
            });
            const transcript = res.transcript?.trim() ?? "";
            if (transcript.length > 0) {
              return {
                transcript,
                text: transcript,
                model: res.route.model,
                language: res.language ?? sourceLang,
                route: res.route,
                audioSeconds: seconds,
              };
            }
            ctx.log?.warn("gemini asr tier returned empty transcript, falling back", {
              model: tier.model,
              language: sourceLang,
            });
          } catch (e) {
            ctx.log?.warn("gemini asr tier failed, falling back", {
              model: tier.model,
              language: sourceLang,
              error: e instanceof Error ? e.name : "unknown",
            });
          }
        }
      }

      // Tier 3: Hypa API ASR (all 8 languages, including Pidgin, and fallback for Tiers 1-2).
      const {
        transcript,
        language: detectedLanguage,
        route,
      } = await hypa.asr({
        audioBase64: audio,
        sourceLang,
        model: hypaModel,
      });
      return {
        transcript,
        text: transcript,
        model: route.model,
        language: detectedLanguage,
        route,
        audioSeconds: seconds,
      };
    },
  };
};

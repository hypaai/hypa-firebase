import { MAX_TTS_CHARS, TTS_CHARS_PER_SECOND } from "../config";
import { badRequest } from "../api/errors";
import {
  GEMINI_FLASH_LITE_TTS,
  GEMINI_FLASH_TTS,
  GEMINI_TTS_TIERS,
  isGeminiTtsLanguageSupported,
  type GeminiTtsTier,
} from "../api/geminiTts";
import type { Route } from "../api/types";
import { optional, required } from "../utils/validate";

function selectGeminiTiers(requestedModel?: string): { tiers: readonly GeminiTtsTier[]; hypaModel?: string } {
  const trimmed = requestedModel?.trim();
  if (!trimmed || trimmed.toLowerCase() === "auto") {
    return { tiers: GEMINI_TTS_TIERS, hypaModel: trimmed };
  }
  const lower = trimmed.toLowerCase();
  if (lower === GEMINI_FLASH_LITE_TTS || lower === `google/${GEMINI_FLASH_LITE_TTS}`) {
    return { tiers: GEMINI_TTS_TIERS, hypaModel: undefined };
  }
  if (lower === GEMINI_FLASH_TTS || lower === `google/${GEMINI_FLASH_TTS}`) {
    return { tiers: GEMINI_TTS_TIERS.slice(1), hypaModel: undefined };
  }
  // Explicit non-Gemini model (e.g. openai/..., hypa/..., meta/...): respect it and go directly to Tier 3 (Hypa).
  return { tiers: [], hypaModel: trimmed };
}

export const tts: Route = (body, hypa, ctx) => {
  const text = required(body, "text", MAX_TTS_CHARS);
  const language = required(body, "language", 64);
  const voice = optional(body, "voice", 64);
  const model = optional(body, "model", 200);
  const { inline } = body;
  if (inline !== undefined && typeof inline !== "boolean") throw badRequest("'inline' must be a boolean.");
  return {
    cost: { requests: 1, seconds: Math.max(1, Math.ceil(text.length / TTS_CHARS_PER_SECOND)) },
    run: async () => {
      const { tiers, hypaModel } = selectGeminiTiers(model);

      // Tiers 1 -> 2: Vertex AI Gemini TTS (when configured and language is supported by the tier).
      if (ctx?.geminiTts && tiers.length > 0) {
        for (const tier of tiers) {
          if (!isGeminiTtsLanguageSupported(tier.model, language)) continue;
          try {
            const res = await ctx.geminiTts.synthesize({
              text,
              language,
              model: tier.model,
              voice,
              timeoutMs: tier.timeoutMs,
            });
            return {
              audioBase64: res.audioBase64,
              mime: res.mime,
              sampleRate: res.sampleRate,
              model: res.route.model,
              voice: res.route.voice,
              route: res.route,
            };
          } catch (e) {
            ctx.log?.warn("gemini tts tier failed, falling back", {
              model: tier.model,
              language,
              error: e instanceof Error ? e.name : "unknown",
            });
          }
        }
      }

      // Tier 3: Hypa API TTS (all 8 languages, including Pidgin, and fallback for Tiers 1-2).
      const { audioUrl, audioBase64, mime, sampleRate, route } = await hypa.tts({
        text,
        language,
        voice,
        model: hypaModel,
        inline: inline === true,
      });
      return { audioUrl, audioBase64, mime, sampleRate, model: route.model, voice: route.voice, route };
    },
  };
};

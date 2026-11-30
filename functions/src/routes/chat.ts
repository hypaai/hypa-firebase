import { DEFAULT_CHAT_MAX_TOKENS, MAX_CHAT_CHARS, MAX_CHAT_MAX_TOKENS, MAX_CHAT_MESSAGES } from "../config";
import { badRequest, tooLarge } from "../api/errors";
import {
  GEMINI_CHAT_TIERS,
  GEMINI_FLASH_CHAT,
  GEMINI_FLASH_LITE_CHAT,
  GEMINI_PRO_CHAT,
  isGeminiChatLanguageSupported,
  type GeminiChatTier,
} from "../api/geminiChat";
import type { ChatMessage } from "../api/hypa";
import type { Route } from "../api/types";
import { optional } from "../utils/validate";

function selectGeminiChatTiers(requestedModel?: string): { tiers: readonly GeminiChatTier[]; hypaModel?: string } {
  const trimmed = requestedModel?.trim();
  if (!trimmed || trimmed.toLowerCase() === "auto") {
    return { tiers: GEMINI_CHAT_TIERS, hypaModel: trimmed };
  }
  const lower = trimmed.toLowerCase();
  if (lower === GEMINI_FLASH_LITE_CHAT || lower === `google/${GEMINI_FLASH_LITE_CHAT}`) {
    return { tiers: GEMINI_CHAT_TIERS, hypaModel: undefined };
  }
  if (lower === GEMINI_FLASH_CHAT || lower === `google/${GEMINI_FLASH_CHAT}`) {
    return { tiers: GEMINI_CHAT_TIERS.slice(1), hypaModel: undefined };
  }
  if (lower === GEMINI_PRO_CHAT || lower === `google/${GEMINI_PRO_CHAT}`) {
    return { tiers: GEMINI_CHAT_TIERS.slice(2), hypaModel: undefined };
  }
  // Explicit non-Gemini model (e.g. meta/...): respect it directly in Tier 5 (Hypa).
  return { tiers: [], hypaModel: trimmed };
}

/** Chat. One request, no audio seconds. An explicit model uses provider/model format. */
export const chat: Route = (body, hypa, ctx) => {
  const system = optional(body, "system", MAX_CHAT_CHARS);
  const language = optional(body, "language", 64);
  const raw = body.messages;
  if (!Array.isArray(raw) || raw.length === 0) throw badRequest("'messages' must be a non-empty array.");
  if (raw.length > MAX_CHAT_MESSAGES) throw tooLarge("Too many messages.");
  const messages: ChatMessage[] = raw.map((m) => {
    if (!["system", "user", "assistant"].includes(m?.role))
      throw badRequest("Each message needs a role of system, user or assistant.");
    if (typeof m.content !== "string" || !m.content.trim()) throw badRequest("Each message needs text 'content'.");
    return { role: m.role, content: m.content };
  });
  const instructions = [system, language && "Answer in " + language + "."].filter(Boolean).join("\n\n");
  if (messages.reduce((n, m) => n + m.content.length, instructions.length) > MAX_CHAT_CHARS)
    throw tooLarge("The conversation is too long.");

  const model = optional(body, "model", 200)?.trim() || undefined;
  if (model && model.toLowerCase() !== "auto" && !/^[^/\s]+\/[^/\s]+(?:\/[^/\s]+)*$/.test(model))
    throw badRequest("'model' must be in provider/model format.");

  const { maxTokens = DEFAULT_CHAT_MAX_TOKENS } = body;
  if (typeof maxTokens !== "number" || !Number.isInteger(maxTokens) || maxTokens < 1)
    throw badRequest("'maxTokens' must be a positive integer.");

  const fullMessages = instructions ? [{ role: "system" as const, content: instructions }, ...messages] : messages;
  const cappedMaxTokens = Math.min(maxTokens, MAX_CHAT_MAX_TOKENS);

  return {
    cost: { requests: 1, seconds: 0 },
    run: async () => {
      const { tiers, hypaModel } = selectGeminiChatTiers(model);
      const geminiAllowed = !language || isGeminiChatLanguageSupported(language);

      // Tiers 2 -> 4: Vertex AI Gemini Chat (when configured and language is supported; skips Pidgin).
      if (ctx?.geminiChat && tiers.length > 0 && geminiAllowed) {
        for (const tier of tiers) {
          try {
            const res = await ctx.geminiChat.generate({
              messages: fullMessages,
              maxTokens: cappedMaxTokens,
              model: tier.model,
              timeoutMs: tier.timeoutMs,
            });
            const content = res.content?.trim() ?? "";
            if (content.length > 0) {
              return { content: res.content, text: res.content, model: res.route.model, route: res.route };
            }
            ctx.log?.warn("gemini chat tier returned empty text, falling back", {
              model: tier.model,
              language,
            });
          } catch (e) {
            ctx.log?.warn("gemini chat tier failed, falling back", {
              model: tier.model,
              language,
              error: e instanceof Error ? e.name : "unknown",
            });
          }
        }
      }

      // Tier 5: Hypa Chat (all 8 languages, including Pidgin, and fallback for Tiers 2-4).
      const { content, route } = await hypa.chat({
        messages: fullMessages,
        model: hypaModel,
        maxTokens: cappedMaxTokens,
      });
      return { content, text: content, model: route.model, route };
    },
  };
};

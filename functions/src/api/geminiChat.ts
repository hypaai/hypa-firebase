import { GoogleAuth } from "google-auth-library";
import { CHAT_TIER_TIMEOUT_MS, REGION } from "../config";
import { isTimeout, timeoutError, upstream } from "./errors";
import type { ChatMessage } from "./hypa";

export const GEMINI_FLASH_LITE_CHAT = "gemini-3.5-flash-lite" as const;
export const GEMINI_FLASH_CHAT = "gemini-3.5-flash" as const;
export const GEMINI_PRO_CHAT = "gemini-3.1-pro" as const;

export type GeminiChatModel =
  | typeof GEMINI_FLASH_LITE_CHAT
  | typeof GEMINI_FLASH_CHAT
  | typeof GEMINI_PRO_CHAT;

export interface GeminiChatTier {
  model: GeminiChatModel;
  timeoutMs: number;
}

export const GEMINI_CHAT_TIERS: readonly GeminiChatTier[] = [
  { model: GEMINI_FLASH_LITE_CHAT, timeoutMs: CHAT_TIER_TIMEOUT_MS.flashLite },
  { model: GEMINI_FLASH_CHAT, timeoutMs: CHAT_TIER_TIMEOUT_MS.flash },
  { model: GEMINI_PRO_CHAT, timeoutMs: CHAT_TIER_TIMEOUT_MS.pro },
];

const GEMINI_CHAT_LANGUAGES = new Set(["en", "fr", "es", "sw", "ha", "ig", "yo"]);

const LANGUAGE_ALIASES: Record<string, string> = {
  en: "en",
  english: "en",
  fr: "fr",
  french: "fr",
  francais: "fr",
  es: "es",
  spanish: "es",
  espanol: "es",
  sw: "sw",
  swahili: "sw",
  kiswahili: "sw",
  ha: "ha",
  hausa: "ha",
  ig: "ig",
  igbo: "ig",
  yo: "yo",
  yoruba: "yo",
  pcm: "pcm",
  pidgin: "pcm",
  "nigerian pidgin": "pcm",
};

/** Normalizes a language code or label (e.g. "Yorùbá", "en-US", "Pidgin") to its canonical Hypa code. */
export function normalizeChatLanguageCode(language: string | undefined): string {
  if (!language) return "";
  const stripped = language
    .normalize("NFD")
    .replace(/[\u0300-\u036f]/g, "")
    .trim()
    .toLowerCase();
  if (!stripped) return "";
  const exact = LANGUAGE_ALIASES[stripped];
  if (exact) return exact;
  const primary = stripped.split(/[-_]/)[0];
  return LANGUAGE_ALIASES[primary] ?? "";
}

/** True when `language` is one of the 7 languages supported by Vertex AI Gemini Chat (excludes Pidgin `pcm`). */
export function isGeminiChatLanguageSupported(language: string | undefined): boolean {
  const code = normalizeChatLanguageCode(language);
  return code !== "" && GEMINI_CHAT_LANGUAGES.has(code);
}

export interface VertexGenerateContentPayload {
  systemInstruction?: { parts: { text: string }[] };
  contents: { role: "user" | "model"; parts: { text: string }[] }[];
  generationConfig: { maxOutputTokens: number };
}

/** Converts OpenAI-style chat messages to Vertex AI `generateContent` request format. */
export function toVertexChatPayload(messages: readonly ChatMessage[], maxTokens: number): VertexGenerateContentPayload {
  const systemParts: string[] = [];
  const contents: { role: "user" | "model"; parts: { text: string }[] }[] = [];

  for (const m of messages) {
    if (m.role === "system") {
      const trimmed = m.content.trim();
      if (trimmed) systemParts.push(trimmed);
    } else {
      contents.push({
        role: m.role === "assistant" ? "model" : "user",
        parts: [{ text: m.content }],
      });
    }
  }

  const payload: VertexGenerateContentPayload = {
    contents,
    generationConfig: { maxOutputTokens: maxTokens },
  };
  if (systemParts.length > 0) {
    payload.systemInstruction = { parts: [{ text: systemParts.join("\n\n") }] };
  }
  return payload;
}

export interface GeminiChatRequest {
  messages: ChatMessage[];
  maxTokens: number;
  model: GeminiChatModel;
  timeoutMs: number;
}

export interface GeminiChatResult {
  content: string;
  route: { provider: "google"; model: GeminiChatModel };
}

export interface GeminiChatApi {
  generate(req: GeminiChatRequest): Promise<GeminiChatResult>;
}

export interface VertexGeminiChatOptions {
  region?: string;
  projectId?: string;
  getAccessToken?: () => Promise<string | null | undefined>;
  getProjectId?: () => Promise<string | null | undefined>;
  fetchImpl?: typeof fetch;
}

/**
 * Calls Vertex AI Gemini (`:generateContent`) for chat Q&A,
 * authenticated via Google Application Default Credentials (no API key secret required).
 */
export class VertexGeminiChatClient implements GeminiChatApi {
  private auth?: GoogleAuth;

  constructor(private readonly opts: VertexGeminiChatOptions = {}) {}

  private getAuth(): GoogleAuth {
    return (this.auth ??= new GoogleAuth({
      scopes: ["https://www.googleapis.com/auth/cloud-platform"],
    }));
  }

  private async resolveProjectId(): Promise<string> {
    const configured =
      this.opts.projectId?.trim() || process.env.GCLOUD_PROJECT?.trim() || process.env.GOOGLE_CLOUD_PROJECT?.trim();
    if (configured) return configured;
    const discovered = this.opts.getProjectId ? await this.opts.getProjectId() : await this.getAuth().getProjectId();
    if (!discovered) throw upstream("Vertex AI project ID is unavailable.", 502, "unavailable", true);
    return discovered;
  }

  private async resolveAccessToken(): Promise<string> {
    const token = this.opts.getAccessToken ? await this.opts.getAccessToken() : await this.getAuth().getAccessToken();
    if (!token) throw upstream("Vertex AI credentials are unavailable.", 502, "unavailable", true);
    return token;
  }

  async generate(req: GeminiChatRequest): Promise<GeminiChatResult> {
    const payload = toVertexChatPayload(req.messages, req.maxTokens);
    if (payload.contents.length === 0) {
      throw upstream("Vertex AI Chat requires at least one non-system message.", 502, "invalid_response", false);
    }

    const region = this.opts.region?.trim() || REGION;
    const [projectId, token] = await Promise.all([this.resolveProjectId(), this.resolveAccessToken()]);

    const url = `https://${region}-aiplatform.googleapis.com/v1/projects/${encodeURIComponent(projectId)}/locations/${encodeURIComponent(region)}/publishers/google/models/${encodeURIComponent(req.model)}:generateContent`;

    const fetchFn = this.opts.fetchImpl ?? fetch;
    let res: Response;
    let bodyText: string;
    try {
      res = await fetchFn(url, {
        method: "POST",
        redirect: "error",
        headers: {
          "content-type": "application/json",
          authorization: `Bearer ${token}`,
        },
        body: JSON.stringify(payload),
        signal: AbortSignal.timeout(req.timeoutMs),
      });
      bodyText = await res.text();
    } catch (e) {
      if (isTimeout(e)) throw timeoutError();
      throw upstream("Could not reach Vertex AI Chat.", 502, "unavailable", true);
    }

    if (!res.ok) {
      const retryable = res.status === 429 || res.status >= 500;
      throw upstream("Vertex AI Chat request failed.", res.status === 429 ? 503 : 502, "unavailable", retryable);
    }

    let parsed: Record<string, unknown>;
    try {
      parsed = JSON.parse(bodyText) as Record<string, unknown>;
    } catch {
      throw upstream("Vertex AI Chat returned unreadable JSON.", 502, "invalid_response", true);
    }

    const candidates = Array.isArray(parsed.candidates) ? parsed.candidates : [];
    const firstCandidate = candidates[0] as Record<string, unknown> | undefined;
    const contentObj = firstCandidate?.content as Record<string, unknown> | undefined;
    const parts = Array.isArray(contentObj?.parts) ? contentObj.parts : [];
    const text = parts
      .filter((p) => {
        const rec = p as Record<string, unknown> | undefined;
        return typeof rec?.text === "string" && rec.thought !== true;
      })
      .map((p) => (p as { text: string }).text)
      .join("")
      .trim();

    if (!text) {
      throw upstream("Vertex AI Chat returned no text.", 502, "invalid_response", true);
    }

    return {
      content: text,
      route: { provider: "google", model: req.model },
    };
  }
}

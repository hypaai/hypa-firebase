import { GoogleAuth } from "google-auth-library";
import { ASR_TIER_TIMEOUT_MS, REGION } from "../config";
import { isTimeout, timeoutError, upstream } from "./errors";

export const GEMINI_FLASH_LITE_ASR = "gemini-3.5-flash-lite" as const;
export const GEMINI_FLASH_ASR = "gemini-3.5-flash" as const;

export type GeminiAsrModel = typeof GEMINI_FLASH_LITE_ASR | typeof GEMINI_FLASH_ASR;

export interface GeminiAsrTier {
  model: GeminiAsrModel;
  timeoutMs: number;
}

export const GEMINI_ASR_TIERS: readonly GeminiAsrTier[] = [
  { model: GEMINI_FLASH_LITE_ASR, timeoutMs: ASR_TIER_TIMEOUT_MS.flashLite },
  { model: GEMINI_FLASH_ASR, timeoutMs: ASR_TIER_TIMEOUT_MS.flash },
];

const GEMINI_ASR_LANGUAGES = new Set(["en", "fr", "es", "sw", "ha", "ig", "yo"]);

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

/** Normalizes a language code or label (e.g. "Yorùbá", "en-US", "Igbo") to its canonical Hypa code. */
export function normalizeAsrLanguageCode(language: string | undefined): string {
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

/** True when `language` is one of the 7 languages supported by Gemini ASR (excludes Pidgin `pcm`). */
export function isGeminiAsrLanguageSupported(language: string | undefined): boolean {
  const code = normalizeAsrLanguageCode(language);
  return code !== "" && GEMINI_ASR_LANGUAGES.has(code);
}

/** Builds the strict verbatim transcription prompt for Vertex AI Gemini ASR. */
export function buildAsrPrompt(language?: string): string {
  const trimmed = language?.trim();
  return (
    "Transcribe the spoken audio verbatim" +
    (trimmed ? ` in ${trimmed}` : "") +
    ". Output only the transcript with no commentary, labels, or translation. If the audio is silent or unintelligible, return an empty string."
  );
}

export interface GeminiAsrRequest {
  audioBase64: string;
  mime?: string;
  language?: string;
  model: GeminiAsrModel;
  timeoutMs: number;
}

export interface GeminiAsrResult {
  transcript: string;
  language?: string;
  route: { provider: "google"; model: GeminiAsrModel };
}

export interface GeminiAsrApi {
  transcribe(req: GeminiAsrRequest): Promise<GeminiAsrResult>;
}

export interface VertexGeminiAsrOptions {
  region?: string;
  projectId?: string;
  getAccessToken?: () => Promise<string | null | undefined>;
  getProjectId?: () => Promise<string | null | undefined>;
  fetchImpl?: typeof fetch;
}

/**
 * Calls Vertex AI Gemini (`:generateContent`) with inline audio for speech-to-text,
 * authenticated via Google Application Default Credentials (no API key secret required).
 */
export class VertexGeminiAsrClient implements GeminiAsrApi {
  private auth?: GoogleAuth;

  constructor(private readonly opts: VertexGeminiAsrOptions = {}) {}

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

  async transcribe(req: GeminiAsrRequest): Promise<GeminiAsrResult> {
    const region = this.opts.region?.trim() || REGION;
    const [projectId, token] = await Promise.all([this.resolveProjectId(), this.resolveAccessToken()]);

    const url = `https://${region}-aiplatform.googleapis.com/v1/projects/${encodeURIComponent(projectId)}/locations/${encodeURIComponent(region)}/publishers/google/models/${encodeURIComponent(req.model)}:generateContent`;

    const payload = {
      contents: [
        {
          role: "user",
          parts: [
            { inlineData: { mimeType: req.mime?.trim() || "audio/wav", data: req.audioBase64 } },
            { text: buildAsrPrompt(req.language) },
          ],
        },
      ],
      generationConfig: {
        temperature: 0,
      },
    };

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
      throw upstream("Could not reach Vertex AI ASR.", 502, "unavailable", true);
    }

    if (!res.ok) {
      const retryable = res.status === 429 || res.status >= 500;
      throw upstream("Vertex AI ASR request failed.", res.status === 429 ? 503 : 502, "unavailable", retryable);
    }

    let parsed: Record<string, unknown>;
    try {
      parsed = JSON.parse(bodyText) as Record<string, unknown>;
    } catch {
      throw upstream("Vertex AI ASR returned unreadable JSON.", 502, "invalid_response", true);
    }

    const candidates = Array.isArray(parsed.candidates) ? parsed.candidates : [];
    const firstCandidate = candidates[0] as Record<string, unknown> | undefined;
    const content = firstCandidate?.content as Record<string, unknown> | undefined;
    const parts = Array.isArray(content?.parts) ? content.parts : [];
    const transcript = parts
      .map((p) => (p as Record<string, unknown> | undefined)?.text)
      .filter((t): t is string => typeof t === "string")
      .join("")
      .trim();

    return {
      transcript,
      language: req.language,
      route: { provider: "google", model: req.model },
    };
  }
}

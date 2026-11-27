import { GoogleAuth } from "google-auth-library";
import { MAX_INLINE_AUDIO_BYTES, REGION, TTS_TIER_TIMEOUT_MS } from "../config";
import { isTimeout, timeoutError, upstream } from "./errors";

export const GEMINI_FLASH_LITE_TTS = "gemini-3.8-flash-lite-tts" as const;
export const GEMINI_FLASH_TTS = "gemini-3.8-flash-tts" as const;

export type GeminiTtsModel = typeof GEMINI_FLASH_LITE_TTS | typeof GEMINI_FLASH_TTS;

export const DEFAULT_GEMINI_TTS_VOICE = "Kore";
export const DEFAULT_PCM_SAMPLE_RATE = 24_000;

export interface GeminiTtsTier {
  model: GeminiTtsModel;
  timeoutMs: number;
}

export const GEMINI_TTS_TIERS: readonly GeminiTtsTier[] = [
  { model: GEMINI_FLASH_LITE_TTS, timeoutMs: TTS_TIER_TIMEOUT_MS.flashLite },
  { model: GEMINI_FLASH_TTS, timeoutMs: TTS_TIER_TIMEOUT_MS.flash },
];

const FLASH_LITE_LANGUAGES = new Set(["en", "fr", "es", "sw", "ha", "yo"]);
const FLASH_LANGUAGES = new Set(["en", "fr", "es", "sw", "ha", "yo", "ig"]);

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
  yo: "yo",
  yoruba: "yo",
  ig: "ig",
  igbo: "ig",
  pcm: "pcm",
  pidgin: "pcm",
  "nigerian pidgin": "pcm",
};

/** Normalizes a language code or label (e.g. "Yorùbá", "en-US", "Igbo") to its canonical Hypa code. */
export function normalizeTtsLanguageCode(language: string | undefined): string {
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

export function isGeminiTtsLanguageSupported(model: GeminiTtsModel, language: string): boolean {
  const code = normalizeTtsLanguageCode(language);
  if (!code) return false;
  return model === GEMINI_FLASH_LITE_TTS ? FLASH_LITE_LANGUAGES.has(code) : FLASH_LANGUAGES.has(code);
}

/** Parses `rate=24000` from a MIME type string, falling back to `fallback` when absent or invalid. */
export function parseSampleRate(mimeType: string, fallback = DEFAULT_PCM_SAMPLE_RATE): number {
  const match = /(?:^|;)\s*rate=(\d+)/i.exec(mimeType);
  if (!match) return fallback;
  const parsed = Number(match[1]);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : fallback;
}

/** Prepends a standard 44-byte RIFF/WAVE header (16-bit signed LE, mono) to raw PCM bytes. */
export function wrapPcmAsWav(pcm: Buffer, sampleRate = DEFAULT_PCM_SAMPLE_RATE): Buffer {
  const channels = 1;
  const bitsPerSample = 16;
  const blockAlign = channels * (bitsPerSample / 8);
  const byteRate = sampleRate * blockAlign;
  const header = Buffer.alloc(44);
  header.write("RIFF", 0);
  header.writeUInt32LE(36 + pcm.length, 4);
  header.write("WAVE", 8);
  header.write("fmt ", 12);
  header.writeUInt32LE(16, 16);
  header.writeUInt16LE(1, 20); // PCM
  header.writeUInt16LE(channels, 22);
  header.writeUInt32LE(sampleRate, 24);
  header.writeUInt32LE(byteRate, 28);
  header.writeUInt16LE(blockAlign, 32);
  header.writeUInt16LE(bitsPerSample, 34);
  header.write("data", 36);
  header.writeUInt32LE(pcm.length, 40);
  return Buffer.concat([header, pcm]);
}

export interface GeminiTtsRequest {
  text: string;
  language: string;
  model: GeminiTtsModel;
  voice?: string;
  timeoutMs: number;
}

export interface GeminiTtsResult {
  audioBase64: string;
  mime: string;
  sampleRate?: number;
  route: { provider: "google"; model: GeminiTtsModel; voice: string };
}

export interface GeminiTtsApi {
  synthesize(req: GeminiTtsRequest): Promise<GeminiTtsResult>;
}

export interface VertexGeminiTtsOptions {
  region?: string;
  projectId?: string;
  getAccessToken?: () => Promise<string | null | undefined>;
  getProjectId?: () => Promise<string | null | undefined>;
  fetchImpl?: typeof fetch;
}

/**
 * Calls Vertex AI Gemini TTS (`:generateContent` with `responseModalities: ["AUDIO"]`)
 * authenticated via Google Application Default Credentials (no API key secret required).
 */
export class VertexGeminiTtsClient implements GeminiTtsApi {
  private auth?: GoogleAuth;

  constructor(private readonly opts: VertexGeminiTtsOptions = {}) {}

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

  async synthesize(req: GeminiTtsRequest): Promise<GeminiTtsResult> {
    const region = this.opts.region?.trim() || REGION;
    const [projectId, token] = await Promise.all([this.resolveProjectId(), this.resolveAccessToken()]);
    const voiceName =
      req.voice?.trim() && req.voice.trim().toLowerCase() !== "auto" ? req.voice.trim() : DEFAULT_GEMINI_TTS_VOICE;

    const url = `https://${region}-aiplatform.googleapis.com/v1/projects/${encodeURIComponent(projectId)}/locations/${encodeURIComponent(region)}/publishers/google/models/${encodeURIComponent(req.model)}:generateContent`;

    const payload = {
      contents: [{ role: "user", parts: [{ text: req.text }] }],
      generationConfig: {
        responseModalities: ["AUDIO"],
        speechConfig: {
          voiceConfig: {
            prebuiltVoiceConfig: {
              voiceName,
            },
          },
        },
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
      throw upstream("Could not reach Vertex AI TTS.", 502, "unavailable", true);
    }

    if (!res.ok) {
      const retryable = res.status === 429 || res.status >= 500;
      throw upstream("Vertex AI TTS request failed.", res.status === 429 ? 503 : 502, "unavailable", retryable);
    }

    let parsed: Record<string, unknown>;
    try {
      parsed = JSON.parse(bodyText) as Record<string, unknown>;
    } catch {
      throw upstream("Vertex AI TTS returned unreadable JSON.", 502, "invalid_response", true);
    }

    const candidates = Array.isArray(parsed.candidates) ? parsed.candidates : [];
    const firstCandidate = candidates[0] as Record<string, unknown> | undefined;
    const content = firstCandidate?.content as Record<string, unknown> | undefined;
    const parts = Array.isArray(content?.parts) ? content.parts : [];
    const audioPart = parts.find((p) => {
      const inlineData = (p as Record<string, unknown> | undefined)?.inlineData as Record<string, unknown> | undefined;
      return typeof inlineData?.data === "string" && inlineData.data.length > 0;
    }) as { inlineData: { data: string; mimeType?: string } } | undefined;

    if (!audioPart) {
      throw upstream("Vertex AI TTS returned no audio data.", 502, "invalid_response", true);
    }

    const rawBase64 = audioPart.inlineData.data;
    const rawMime = (audioPart.inlineData.mimeType || "audio/L16;rate=24000").trim();
    const baseMime = rawMime.split(";")[0].trim().toLowerCase();

    let audioBase64: string;
    let mime: string;
    let sampleRate: number | undefined;

    if (baseMime === "audio/l16" || baseMime === "audio/pcm") {
      sampleRate = parseSampleRate(rawMime, DEFAULT_PCM_SAMPLE_RATE);
      const pcm = Buffer.from(rawBase64, "base64");
      const wav = wrapPcmAsWav(pcm, sampleRate);
      if (wav.length > MAX_INLINE_AUDIO_BYTES) {
        throw upstream("Vertex AI TTS returned audio that was too large.", 502, "invalid_response", false);
      }
      audioBase64 = wav.toString("base64");
      mime = "audio/wav";
    } else {
      if (Buffer.byteLength(rawBase64, "base64") > MAX_INLINE_AUDIO_BYTES) {
        throw upstream("Vertex AI TTS returned audio that was too large.", 502, "invalid_response", false);
      }
      audioBase64 = rawBase64;
      mime = baseMime || "audio/wav";
      const rateMatch = /(?:^|;)\s*rate=(\d+)/i.exec(rawMime);
      if (rateMatch) sampleRate = Number(rateMatch[1]);
    }

    return {
      audioBase64,
      mime,
      sampleRate,
      route: { provider: "google", model: req.model, voice: voiceName },
    };
  }
}

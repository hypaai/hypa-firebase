import { describe, expect, it, vi } from "vitest";
import {
  buildAsrPrompt,
  GEMINI_FLASH_ASR,
  GEMINI_FLASH_LITE_ASR,
  isGeminiAsrLanguageSupported,
  normalizeAsrLanguageCode,
  VertexGeminiAsrClient,
  type GeminiAsrApi,
  type GeminiAsrRequest,
} from "../src/api/geminiAsr";
import { ProxyError } from "../src/api/errors";
import { handleRequest } from "../src/api/handler";
import { ASR_TIER_TIMEOUT_MS } from "../src/config";
import { deps, fakeHypa, request, wav } from "./helpers";

const SAMPLE_AUDIO = wav(1).toString("base64");

describe("geminiAsr language gating & prompt", () => {
  it("normalizes codes, English/native labels, diacritics, and BCP-47 tags", () => {
    expect(normalizeAsrLanguageCode("en")).toBe("en");
    expect(normalizeAsrLanguageCode("English")).toBe("en");
    expect(normalizeAsrLanguageCode("en-US")).toBe("en");
    expect(normalizeAsrLanguageCode("fr")).toBe("fr");
    expect(normalizeAsrLanguageCode("French")).toBe("fr");
    expect(normalizeAsrLanguageCode("es")).toBe("es");
    expect(normalizeAsrLanguageCode("Spanish")).toBe("es");
    expect(normalizeAsrLanguageCode("sw")).toBe("sw");
    expect(normalizeAsrLanguageCode("Swahili")).toBe("sw");
    expect(normalizeAsrLanguageCode("ha")).toBe("ha");
    expect(normalizeAsrLanguageCode("Hausa")).toBe("ha");
    expect(normalizeAsrLanguageCode("ig")).toBe("ig");
    expect(normalizeAsrLanguageCode("Igbo")).toBe("ig");
    expect(normalizeAsrLanguageCode("yo")).toBe("yo");
    expect(normalizeAsrLanguageCode("Yoruba")).toBe("yo");
    expect(normalizeAsrLanguageCode("Yorùbá")).toBe("yo");
    expect(normalizeAsrLanguageCode("pcm")).toBe("pcm");
    expect(normalizeAsrLanguageCode("Pidgin")).toBe("pcm");
    expect(normalizeAsrLanguageCode("Nigerian Pidgin")).toBe("pcm");
    expect(normalizeAsrLanguageCode("klingon")).toBe("");
  });

  it("supports all 7 Gemini ASR languages and excludes Pidgin (pcm)", () => {
    for (const lang of [
      "en",
      "English",
      "fr",
      "French",
      "es",
      "Spanish",
      "sw",
      "Swahili",
      "ha",
      "Hausa",
      "ig",
      "Igbo",
      "yo",
      "Yoruba",
      "Yorùbá",
    ]) {
      expect(isGeminiAsrLanguageSupported(lang)).toBe(true);
    }

    expect(isGeminiAsrLanguageSupported("pcm")).toBe(false);
    expect(isGeminiAsrLanguageSupported("Pidgin")).toBe(false);
    expect(isGeminiAsrLanguageSupported("Nigerian Pidgin")).toBe(false);
    expect(isGeminiAsrLanguageSupported("")).toBe(false);
    expect(isGeminiAsrLanguageSupported(undefined)).toBe(false);
  });

  it("builds strict verbatim prompt with and without language", () => {
    expect(buildAsrPrompt("Yoruba")).toBe(
      "Transcribe the spoken audio verbatim in Yoruba. Output only the transcript with no commentary, labels, or translation. If the audio is silent or unintelligible, return an empty string.",
    );
    expect(buildAsrPrompt(undefined)).toBe(
      "Transcribe the spoken audio verbatim. Output only the transcript with no commentary, labels, or translation. If the audio is silent or unintelligible, return an empty string.",
    );
  });
});

describe("VertexGeminiAsrClient", () => {
  it("calls Vertex AI with ADC Bearer token, inline audio, and temperature 0", async () => {
    const seen: { url: string; init: RequestInit }[] = [];
    const fetchImpl = (async (url: string | URL, init: RequestInit) => {
      seen.push({ url: String(url), init });
      return new Response(
        JSON.stringify({
          candidates: [
            {
              content: {
                parts: [{ text: "  Why did the tortoise trick the birds?  " }],
              },
            },
          ],
        }),
        { status: 200 },
      );
    }) as typeof fetch;

    const client = new VertexGeminiAsrClient({
      region: "us-central1",
      projectId: "demo-project",
      getAccessToken: async () => "adc-token-asr",
      fetchImpl,
    });

    const res = await client.transcribe({
      audioBase64: SAMPLE_AUDIO,
      mime: "audio/wav",
      language: "English",
      model: GEMINI_FLASH_LITE_ASR,
      timeoutMs: ASR_TIER_TIMEOUT_MS.flashLite,
    });

    expect(seen).toHaveLength(1);
    expect(seen[0].url).toBe(
      "https://us-central1-aiplatform.googleapis.com/v1/projects/demo-project/locations/us-central1/publishers/google/models/gemini-3.5-flash-lite:generateContent",
    );
    expect((seen[0].init.headers as Record<string, string>).authorization).toBe("Bearer adc-token-asr");
    expect(JSON.parse(String(seen[0].init.body))).toEqual({
      contents: [
        {
          role: "user",
          parts: [
            { inlineData: { mimeType: "audio/wav", data: SAMPLE_AUDIO } },
            { text: buildAsrPrompt("English") },
          ],
        },
      ],
      generationConfig: { temperature: 0 },
    });

    expect(res).toEqual({
      transcript: "Why did the tortoise trick the birds?",
      language: "English",
      route: { provider: "google", model: GEMINI_FLASH_LITE_ASR },
    });
  });

  it("defaults mimeType to audio/wav when mime is omitted", async () => {
    let sentBody: unknown;
    const client = new VertexGeminiAsrClient({
      projectId: "demo-project",
      getAccessToken: async () => "adc-token",
      fetchImpl: (async (_url: string | URL, init?: RequestInit) => {
        sentBody = JSON.parse(String(init?.body));
        return new Response(
          JSON.stringify({ candidates: [{ content: { parts: [{ text: "Bonjour" }] } }] }),
          { status: 200 },
        );
      }) as typeof fetch,
    });

    const res = await client.transcribe({
      audioBase64: SAMPLE_AUDIO,
      model: GEMINI_FLASH_ASR,
      timeoutMs: ASR_TIER_TIMEOUT_MS.flash,
    });

    expect((sentBody as { contents: { parts: { inlineData?: { mimeType: string } }[] }[] }).contents[0].parts[0].inlineData?.mimeType).toBe(
      "audio/wav",
    );
    expect(res.transcript).toBe("Bonjour");
  });
});

describe("/hypa/asr 3-tier fallback chain", () => {
  function fakeGemini(
    handler: (
      req: GeminiAsrRequest,
    ) => Promise<ReturnType<GeminiAsrApi["transcribe"]> extends Promise<infer R> ? R : never>,
  ) {
    const seen: GeminiAsrRequest[] = [];
    const api: GeminiAsrApi = {
      transcribe: async (req) => {
        seen.push(req);
        return handler(req);
      },
    };
    return { seen, api };
  }

  it("uses Tier 1 (flash-lite) first for supported languages without touching Tier 2 or Tier 3", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async (req) => ({
      transcript: "Kí ló ṣẹlẹ̀?",
      language: req.language,
      route: { provider: "google", model: req.model },
    }));

    const r = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "Yorùbá" }),
      deps({ hypa, geminiAsr: gemini.api }),
    );

    expect(r.status).toBe(200);
    expect(gemini.seen).toHaveLength(1);
    expect(gemini.seen[0]).toMatchObject({
      model: GEMINI_FLASH_LITE_ASR,
      timeoutMs: ASR_TIER_TIMEOUT_MS.flashLite,
      language: "Yorùbá",
    });
    expect(hypa.calls).toEqual([]);
    expect(r.body).toMatchObject({
      transcript: "Kí ló ṣẹlẹ̀?",
      text: "Kí ló ṣẹlẹ̀?",
      model: GEMINI_FLASH_LITE_ASR,
      language: "Yorùbá",
      route: { provider: "google", model: GEMINI_FLASH_LITE_ASR },
      audioSeconds: 1,
    });
  });

  it("falls back from Tier 1 (flash-lite) to Tier 2 (flash) on error/timeout", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async (req) => {
      if (req.model === GEMINI_FLASH_LITE_ASR) {
        throw new ProxyError("upstream", 504, "timeout", { reason: "timeout" });
      }
      return {
        transcript: "What did the elder say?",
        language: req.language,
        route: { provider: "google", model: req.model },
      };
    });

    const r = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "English" }),
      deps({ hypa, geminiAsr: gemini.api }),
    );

    expect(r.status).toBe(200);
    expect(gemini.seen.map((s) => [s.model, s.timeoutMs])).toEqual([
      [GEMINI_FLASH_LITE_ASR, ASR_TIER_TIMEOUT_MS.flashLite],
      [GEMINI_FLASH_ASR, ASR_TIER_TIMEOUT_MS.flash],
    ]);
    expect(hypa.calls).toEqual([]);
    expect(r.body).toMatchObject({
      transcript: "What did the elder say?",
      text: "What did the elder say?",
      model: GEMINI_FLASH_ASR,
      route: { provider: "google", model: GEMINI_FLASH_ASR },
    });
  });

  it("falls back on empty or whitespace-only transcripts down to Tier 2 and Tier 3", async () => {
    const hypa = fakeHypa();
    const geminiEmptyTier1 = fakeGemini(async (req) => ({
      transcript: req.model === GEMINI_FLASH_LITE_ASR ? "   " : "Ndewo",
      language: req.language,
      route: { provider: "google", model: req.model },
    }));

    const r1 = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "Igbo" }),
      deps({ hypa, geminiAsr: geminiEmptyTier1.api }),
    );
    expect(r1.status).toBe(200);
    expect(geminiEmptyTier1.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_LITE_ASR, GEMINI_FLASH_ASR]);
    expect(hypa.calls).toEqual([]);
    expect(r1.body).toMatchObject({ transcript: "Ndewo", model: GEMINI_FLASH_ASR });

    const geminiBothEmpty = fakeGemini(async (req) => ({
      transcript: "",
      language: req.language,
      route: { provider: "google", model: req.model },
    }));

    const r2 = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "Hausa" }),
      deps({ hypa, geminiAsr: geminiBothEmpty.api }),
    );
    expect(r2.status).toBe(200);
    expect(geminiBothEmpty.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_LITE_ASR, GEMINI_FLASH_ASR]);
    expect(hypa.calls).toEqual(["asr"]);
    expect(r2.body).toMatchObject({
      transcript: "bawo ni",
      text: "bawo ni",
      model: "asr-1",
      route: { model: "asr-1" },
    });
  });

  it("falls back from Tier 1 -> Tier 2 -> Tier 3 (Hypa) when both Gemini tiers fail", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async () => {
      throw new Error("Vertex 503");
    });

    const r = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "Swahili" }),
      deps({ hypa, geminiAsr: gemini.api }),
    );

    expect(r.status).toBe(200);
    expect(gemini.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_LITE_ASR, GEMINI_FLASH_ASR]);
    expect(hypa.calls).toEqual(["asr"]);
    expect(r.body).toMatchObject({ transcript: "bawo ni", model: "asr-1" });
  });

  it("skips Tiers 1-2 immediately for Nigerian Pidgin (pcm / Pidgin) and goes straight to Tier 3 (Hypa)", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async () => {
      throw new Error("should never be called for Pidgin");
    });

    for (const sourceLang of ["pcm", "Pidgin", "Nigerian Pidgin"]) {
      const r = await handleRequest(
        request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang }),
        deps({ hypa, geminiAsr: gemini.api }),
      );
      expect(r.status).toBe(200);
      expect(r.body).toMatchObject({ transcript: "bawo ni", model: "asr-1" });
    }
    expect(gemini.seen).toHaveLength(0);
    expect(hypa.calls).toEqual(["asr", "asr", "asr"]);
  });

  it("falls back seamlessly to Tier 3 (Hypa) when ADC is unavailable (local emulator)", async () => {
    const hypa = fakeHypa();
    const vertexWithoutAdc = new VertexGeminiAsrClient({
      projectId: "demo-project",
      getAccessToken: async () => {
        throw new Error("Could not load the default credentials");
      },
    });

    const r = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "English" }),
      deps({ hypa, geminiAsr: vertexWithoutAdc }),
    );

    expect(r.status).toBe(200);
    expect(hypa.calls).toEqual(["asr"]);
    expect(r.body).toMatchObject({ transcript: "bawo ni", model: "asr-1" });
  });

  it("honors explicit non-Gemini model pins and starts at the pinned Gemini tier while still falling back", async () => {
    const seenHypaModels: (string | undefined)[] = [];
    const hypa = fakeHypa({
      asr: async (i) => {
        seenHypaModels.push(i.model);
        return {
          transcript: "pinned transcript",
          language: i.sourceLang,
          route: { provider: "openai", model: i.model ?? "auto" },
        };
      },
    });
    const gemini = fakeGemini(async () => {
      throw new Error("gemini down");
    });

    const nonGemini = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "English", model: "openai/whisper-1" }),
      deps({ hypa, geminiAsr: gemini.api }),
    );
    expect(nonGemini.status).toBe(200);
    expect(gemini.seen).toHaveLength(0);
    expect(seenHypaModels).toEqual(["openai/whisper-1"]);

    const flashPinned = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "English", model: "google/gemini-3.5-flash" }),
      deps({ hypa, geminiAsr: gemini.api }),
    );
    expect(flashPinned.status).toBe(200);
    expect(gemini.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_ASR]);
    expect(seenHypaModels).toEqual(["openai/whisper-1", undefined]);

    const flashLitePinned = await handleRequest(
      request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "English", model: "google/gemini-3.5-flash-lite" }),
      deps({ hypa, geminiAsr: gemini.api }),
    );
    expect(flashLitePinned.status).toBe(200);
    expect(gemini.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_ASR, GEMINI_FLASH_LITE_ASR, GEMINI_FLASH_ASR]);
    expect(seenHypaModels).toEqual(["openai/whisper-1", undefined, undefined]);
  });

  it("refunds quota if all 3 tiers fail", async () => {
    const hypa = fakeHypa({
      asr: async () => {
        throw new ProxyError("upstream", 502, "down", { reason: "unavailable" });
      },
    });
    const gemini = fakeGemini(async () => {
      throw new Error("gemini down");
    });
    const warn = vi.fn();
    const d = deps({ hypa, geminiAsr: gemini.api, log: { info: vi.fn(), warn, error: vi.fn() } });

    const r = await handleRequest(request("/hypa/asr", { audioBase64: SAMPLE_AUDIO, sourceLang: "English" }), d);
    expect(r.status).toBe(502);
    expect(warn).toHaveBeenCalledTimes(3); // 2 Gemini tier warnings + 1 handler rejection warning
    expect(d.quota.users.get("user-1")).toEqual({ seconds: 0, requests: 0 });
    expect(d.quota.global).toEqual({ seconds: 0, requests: 0 });
  });
});

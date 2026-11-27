import { describe, expect, it, vi } from "vitest";
import {
  GEMINI_FLASH_LITE_TTS,
  GEMINI_FLASH_TTS,
  isGeminiTtsLanguageSupported,
  normalizeTtsLanguageCode,
  parseSampleRate,
  VertexGeminiTtsClient,
  wrapPcmAsWav,
  type GeminiTtsApi,
  type GeminiTtsRequest,
} from "../src/api/geminiTts";
import { ProxyError } from "../src/api/errors";
import { handleRequest } from "../src/api/handler";
import { TTS_TIER_TIMEOUT_MS } from "../src/config";
import { deps, fakeHypa, request } from "./helpers";

describe("geminiTts language gating & WAV wrapping", () => {
  it("normalizes codes, English/native labels, diacritics, and BCP-47 tags", () => {
    expect(normalizeTtsLanguageCode("en")).toBe("en");
    expect(normalizeTtsLanguageCode("English")).toBe("en");
    expect(normalizeTtsLanguageCode("en-US")).toBe("en");
    expect(normalizeTtsLanguageCode("fr")).toBe("fr");
    expect(normalizeTtsLanguageCode("French")).toBe("fr");
    expect(normalizeTtsLanguageCode("es")).toBe("es");
    expect(normalizeTtsLanguageCode("Spanish")).toBe("es");
    expect(normalizeTtsLanguageCode("sw")).toBe("sw");
    expect(normalizeTtsLanguageCode("Swahili")).toBe("sw");
    expect(normalizeTtsLanguageCode("ha")).toBe("ha");
    expect(normalizeTtsLanguageCode("Hausa")).toBe("ha");
    expect(normalizeTtsLanguageCode("yo")).toBe("yo");
    expect(normalizeTtsLanguageCode("Yoruba")).toBe("yo");
    expect(normalizeTtsLanguageCode("Yorùbá")).toBe("yo");
    expect(normalizeTtsLanguageCode("ig")).toBe("ig");
    expect(normalizeTtsLanguageCode("Igbo")).toBe("ig");
    expect(normalizeTtsLanguageCode("pcm")).toBe("pcm");
    expect(normalizeTtsLanguageCode("Pidgin")).toBe("pcm");
    expect(normalizeTtsLanguageCode("Nigerian Pidgin")).toBe("pcm");
    expect(normalizeTtsLanguageCode("klingon")).toBe("");
  });

  it("gates Tier 1 (6 languages), Tier 2 (adds Igbo), and excludes Pidgin from both", () => {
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
      "yo",
      "Yorùbá",
    ]) {
      expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_LITE_TTS, lang)).toBe(true);
      expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_TTS, lang)).toBe(true);
    }
    expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_LITE_TTS, "ig")).toBe(false);
    expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_LITE_TTS, "Igbo")).toBe(false);
    expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_TTS, "ig")).toBe(true);
    expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_TTS, "Igbo")).toBe(true);

    expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_LITE_TTS, "pcm")).toBe(false);
    expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_LITE_TTS, "Pidgin")).toBe(false);
    expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_TTS, "pcm")).toBe(false);
    expect(isGeminiTtsLanguageSupported(GEMINI_FLASH_TTS, "Pidgin")).toBe(false);
  });

  it("prepends a valid 44-byte RIFF/WAVE header to raw 16-bit mono PCM", () => {
    const pcm = Buffer.from([0x01, 0x02, 0x03, 0x04, 0x05, 0x06]);
    const wav = wrapPcmAsWav(pcm, 24000);
    expect(wav.length).toBe(44 + pcm.length);
    expect(wav.toString("ascii", 0, 4)).toBe("RIFF");
    expect(wav.readUInt32LE(4)).toBe(36 + pcm.length);
    expect(wav.toString("ascii", 8, 12)).toBe("WAVE");
    expect(wav.toString("ascii", 12, 16)).toBe("fmt ");
    expect(wav.readUInt32LE(16)).toBe(16);
    expect(wav.readUInt16LE(20)).toBe(1); // PCM
    expect(wav.readUInt16LE(22)).toBe(1); // mono
    expect(wav.readUInt32LE(24)).toBe(24000); // sampleRate
    expect(wav.readUInt32LE(28)).toBe(48000); // byteRate
    expect(wav.readUInt16LE(32)).toBe(2); // blockAlign
    expect(wav.readUInt16LE(34)).toBe(16); // bitsPerSample
    expect(wav.toString("ascii", 36, 40)).toBe("data");
    expect(wav.readUInt32LE(40)).toBe(pcm.length);
    expect(wav.subarray(44).equals(pcm)).toBe(true);

    expect(parseSampleRate("audio/L16;codec=pcm;rate=16000")).toBe(16000);
    expect(parseSampleRate("audio/pcm")).toBe(24000);
  });
});

describe("VertexGeminiTtsClient", () => {
  it("calls Vertex AI with ADC Bearer token and wraps raw PCM as WAV", async () => {
    const seen: { url: string; init: RequestInit }[] = [];
    const pcm = Buffer.from([0x10, 0x20, 0x30, 0x40]);
    const fetchImpl = (async (url: string | URL, init: RequestInit) => {
      seen.push({ url: String(url), init });
      return new Response(
        JSON.stringify({
          candidates: [
            {
              content: {
                parts: [
                  {
                    inlineData: {
                      mimeType: "audio/L16;codec=pcm;rate=24000",
                      data: pcm.toString("base64"),
                    },
                  },
                ],
              },
            },
          ],
        }),
        { status: 200 },
      );
    }) as typeof fetch;

    const client = new VertexGeminiTtsClient({
      region: "us-central1",
      projectId: "demo-project",
      getAccessToken: async () => "adc-token-123",
      fetchImpl,
    });

    const res = await client.synthesize({
      text: "Hello campfire",
      language: "English",
      model: GEMINI_FLASH_LITE_TTS,
      timeoutMs: 7_000,
    });

    expect(seen).toHaveLength(1);
    expect(seen[0].url).toBe(
      "https://us-central1-aiplatform.googleapis.com/v1/projects/demo-project/locations/us-central1/publishers/google/models/gemini-3.8-flash-lite-tts:generateContent",
    );
    expect((seen[0].init.headers as Record<string, string>).authorization).toBe("Bearer adc-token-123");
    expect(JSON.parse(String(seen[0].init.body))).toEqual({
      contents: [{ role: "user", parts: [{ text: "Hello campfire" }] }],
      generationConfig: {
        responseModalities: ["AUDIO"],
        speechConfig: {
          voiceConfig: {
            prebuiltVoiceConfig: { voiceName: "Kore" },
          },
        },
      },
    });

    expect(res.mime).toBe("audio/wav");
    expect(res.sampleRate).toBe(24000);
    expect(res.route).toEqual({ provider: "google", model: GEMINI_FLASH_LITE_TTS, voice: "Kore" });
    const decoded = Buffer.from(res.audioBase64, "base64");
    expect(decoded.toString("ascii", 0, 4)).toBe("RIFF");
    expect(decoded.subarray(44).equals(pcm)).toBe(true);
  });

  it("passes through already-encoded WAV/MP3/OGG without re-wrapping", async () => {
    const mp3Base64 = Buffer.from("ID3fake-mp3").toString("base64");
    const client = new VertexGeminiTtsClient({
      projectId: "demo-project",
      getAccessToken: async () => "adc-token",
      fetchImpl: (async () =>
        new Response(
          JSON.stringify({
            candidates: [{ content: { parts: [{ inlineData: { mimeType: "audio/mpeg", data: mp3Base64 } }] } }],
          }),
          { status: 200 },
        )) as typeof fetch,
    });

    const res = await client.synthesize({
      text: "Bonjour",
      language: "French",
      model: GEMINI_FLASH_TTS,
      voice: "Puck",
      timeoutMs: 8_000,
    });

    expect(res.audioBase64).toBe(mp3Base64);
    expect(res.mime).toBe("audio/mpeg");
    expect(res.route).toEqual({ provider: "google", model: GEMINI_FLASH_TTS, voice: "Puck" });
  });
});

describe("/hypa/tts 3-tier fallback chain", () => {
  function fakeGemini(
    handler: (
      req: GeminiTtsRequest,
    ) => Promise<ReturnType<GeminiTtsApi["synthesize"]> extends Promise<infer R> ? R : never>,
  ) {
    const seen: GeminiTtsRequest[] = [];
    const api: GeminiTtsApi = {
      synthesize: async (req) => {
        seen.push(req);
        return handler(req);
      },
    };
    return { seen, api };
  }

  it("uses Tier 1 (flash-lite) first for supported languages without touching Tier 2 or Tier 3", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async (req) => ({
      audioBase64: "V0FW",
      mime: "audio/wav",
      sampleRate: 24000,
      route: { provider: "google", model: req.model, voice: "Kore" },
    }));

    const r = await handleRequest(
      request("/hypa/tts", { text: "Báwo ni", language: "Yorùbá" }),
      deps({ hypa, geminiTts: gemini.api }),
    );

    expect(r.status).toBe(200);
    expect(gemini.seen).toHaveLength(1);
    expect(gemini.seen[0]).toMatchObject({
      model: GEMINI_FLASH_LITE_TTS,
      timeoutMs: TTS_TIER_TIMEOUT_MS.flashLite,
    });
    expect(hypa.calls).toEqual([]);
    expect(r.body).toMatchObject({
      audioBase64: "V0FW",
      mime: "audio/wav",
      sampleRate: 24000,
      model: GEMINI_FLASH_LITE_TTS,
      voice: "Kore",
      route: { provider: "google", model: GEMINI_FLASH_LITE_TTS, voice: "Kore" },
    });
  });

  it("falls back from Tier 1 (flash-lite) to Tier 2 (flash) on timeout/error", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async (req) => {
      if (req.model === GEMINI_FLASH_LITE_TTS) throw new ProxyError("upstream", 504, "timeout", { reason: "timeout" });
      return {
        audioBase64: "RkxBU0g=",
        mime: "audio/wav",
        sampleRate: 24000,
        route: { provider: "google", model: req.model, voice: "Kore" },
      };
    });

    const r = await handleRequest(
      request("/hypa/tts", { text: "Hello", language: "English" }),
      deps({ hypa, geminiTts: gemini.api }),
    );

    expect(r.status).toBe(200);
    expect(gemini.seen.map((s) => [s.model, s.timeoutMs])).toEqual([
      [GEMINI_FLASH_LITE_TTS, TTS_TIER_TIMEOUT_MS.flashLite],
      [GEMINI_FLASH_TTS, TTS_TIER_TIMEOUT_MS.flash],
    ]);
    expect(hypa.calls).toEqual([]);
    expect(r.body).toMatchObject({
      audioBase64: "RkxBU0g=",
      model: GEMINI_FLASH_TTS,
      route: { provider: "google", model: GEMINI_FLASH_TTS, voice: "Kore" },
    });
  });

  it("falls back from Tier 1 -> Tier 2 -> Tier 3 (Hypa) when both Gemini tiers fail", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async () => {
      throw new Error("Vertex 503");
    });

    const r = await handleRequest(
      request("/hypa/tts", { text: "Sannu", language: "Hausa", inline: true }),
      deps({ hypa, geminiTts: gemini.api }),
    );

    expect(r.status).toBe(200);
    expect(gemini.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_LITE_TTS, GEMINI_FLASH_TTS]);
    expect(hypa.calls).toEqual(["tts"]);
    expect(r.body).toMatchObject({
      audioBase64: "YXVkaW8=",
      mime: "audio/mpeg",
      route: { provider: "hypaai", model: "auto-1", voice: "Ife" },
    });
  });

  it("skips Tier 1 for Igbo and starts directly at Tier 2 (flash), falling back to Hypa on failure", async () => {
    const hypa = fakeHypa();
    const geminiOk = fakeGemini(async (req) => ({
      audioBase64: "SUdCTw==",
      mime: "audio/wav",
      sampleRate: 24000,
      route: { provider: "google", model: req.model, voice: "Kore" },
    }));

    const ok = await handleRequest(
      request("/hypa/tts", { text: "Ndewo", language: "Igbo" }),
      deps({ hypa, geminiTts: geminiOk.api }),
    );
    expect(ok.status).toBe(200);
    expect(geminiOk.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_TTS]);
    expect(hypa.calls).toEqual([]);

    const geminiFail = fakeGemini(async () => {
      throw new Error("flash failed");
    });
    const fallback = await handleRequest(
      request("/hypa/tts", { text: "Ndewo", language: "ig", inline: true }),
      deps({ hypa, geminiTts: geminiFail.api }),
    );
    expect(fallback.status).toBe(200);
    expect(geminiFail.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_TTS]);
    expect(hypa.calls).toEqual(["tts"]);
  });

  it("skips Tiers 1-2 immediately for Nigerian Pidgin (pcm / Pidgin) and goes straight to Tier 3 (Hypa)", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async () => {
      throw new Error("should never be called for Pidgin");
    });

    for (const language of ["pcm", "Pidgin"]) {
      const r = await handleRequest(
        request("/hypa/tts", { text: "How far?", language, inline: true }),
        deps({ hypa, geminiTts: gemini.api }),
      );
      expect(r.status).toBe(200);
      expect(r.body).toMatchObject({ route: { provider: "hypaai" } });
    }
    expect(gemini.seen).toHaveLength(0);
    expect(hypa.calls).toEqual(["tts", "tts"]);
  });

  it("falls back seamlessly to Tier 3 (Hypa) when ADC is unavailable (local emulator)", async () => {
    const hypa = fakeHypa();
    const vertexWithoutAdc = new VertexGeminiTtsClient({
      projectId: "demo-project",
      getAccessToken: async () => {
        throw new Error("Could not load the default credentials");
      },
    });

    const r = await handleRequest(
      request("/hypa/tts", { text: "Hello", language: "English", inline: true }),
      deps({ hypa, geminiTts: vertexWithoutAdc }),
    );

    expect(r.status).toBe(200);
    expect(hypa.calls).toEqual(["tts"]);
    expect(r.body).toMatchObject({ audioBase64: "YXVkaW8=", route: { provider: "hypaai" } });
  });

  it("respects explicit Hypa/OpenAI model pins and starts at Tier 2 when google/gemini-3.8-flash-tts is requested", async () => {
    const seenHypaModels: (string | undefined)[] = [];
    const hypa = fakeHypa({
      tts: async (i) => {
        seenHypaModels.push(i.model);
        return {
          audioBase64: "YXVkaW8=",
          mime: "audio/mpeg",
          route: { provider: "openai", model: i.model ?? "auto", voice: "alloy" },
        };
      },
    });
    const gemini = fakeGemini(async () => {
      throw new Error("gemini down");
    });

    const pinned = await handleRequest(
      request("/hypa/tts", { text: "Hello", language: "English", model: "openai/gpt-4o-mini-tts", inline: true }),
      deps({ hypa, geminiTts: gemini.api }),
    );
    expect(pinned.status).toBe(200);
    expect(gemini.seen).toHaveLength(0);
    expect(seenHypaModels).toEqual(["openai/gpt-4o-mini-tts"]);

    const flashPinned = await handleRequest(
      request("/hypa/tts", { text: "Hello", language: "English", model: "google/gemini-3.8-flash-tts", inline: true }),
      deps({ hypa, geminiTts: gemini.api }),
    );
    expect(flashPinned.status).toBe(200);
    expect(gemini.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_TTS]);
    expect(seenHypaModels).toEqual(["openai/gpt-4o-mini-tts", undefined]);
  });

  it("refunds quota if all 3 tiers fail", async () => {
    const hypa = fakeHypa({
      tts: async () => {
        throw new ProxyError("upstream", 502, "down", { reason: "unavailable" });
      },
    });
    const gemini = fakeGemini(async () => {
      throw new Error("gemini down");
    });
    const warn = vi.fn();
    const d = deps({ hypa, geminiTts: gemini.api, log: { info: vi.fn(), warn, error: vi.fn() } });

    const r = await handleRequest(request("/hypa/tts", { text: "Hello", language: "English" }), d);
    expect(r.status).toBe(502);
    expect(warn).toHaveBeenCalledTimes(3); // 2 Gemini tier warnings + 1 handler rejection warning
    expect(d.quota.users.get("user-1")).toEqual({ seconds: 0, requests: 0 });
    expect(d.quota.global).toEqual({ seconds: 0, requests: 0 });
  });
});

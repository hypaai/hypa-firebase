import { describe, expect, it, vi } from "vitest";
import {
  GEMINI_FLASH_CHAT,
  GEMINI_FLASH_LITE_CHAT,
  GEMINI_PRO_CHAT,
  isGeminiChatLanguageSupported,
  normalizeChatLanguageCode,
  toVertexChatPayload,
  VertexGeminiChatClient,
  type GeminiChatApi,
  type GeminiChatRequest,
} from "../src/api/geminiChat";
import { ProxyError } from "../src/api/errors";
import { handleRequest } from "../src/api/handler";
import { HypaHttpClient } from "../src/api/hypa";
import { CHAT_TIER_TIMEOUT_MS } from "../src/config";
import { deps, fakeHypa, request } from "./helpers";

describe("geminiChat language gating & payload conversion", () => {
  it("normalizes codes, English/native labels, diacritics, and BCP-47 tags", () => {
    expect(normalizeChatLanguageCode("en")).toBe("en");
    expect(normalizeChatLanguageCode("English")).toBe("en");
    expect(normalizeChatLanguageCode("en-US")).toBe("en");
    expect(normalizeChatLanguageCode("fr")).toBe("fr");
    expect(normalizeChatLanguageCode("French")).toBe("fr");
    expect(normalizeChatLanguageCode("Français")).toBe("fr");
    expect(normalizeChatLanguageCode("es")).toBe("es");
    expect(normalizeChatLanguageCode("Español")).toBe("es");
    expect(normalizeChatLanguageCode("sw")).toBe("sw");
    expect(normalizeChatLanguageCode("Kiswahili")).toBe("sw");
    expect(normalizeChatLanguageCode("ha")).toBe("ha");
    expect(normalizeChatLanguageCode("Hausa")).toBe("ha");
    expect(normalizeChatLanguageCode("ig")).toBe("ig");
    expect(normalizeChatLanguageCode("Igbo")).toBe("ig");
    expect(normalizeChatLanguageCode("yo")).toBe("yo");
    expect(normalizeChatLanguageCode("Yorùbá")).toBe("yo");
    expect(normalizeChatLanguageCode("pcm")).toBe("pcm");
    expect(normalizeChatLanguageCode("Pidgin")).toBe("pcm");
    expect(normalizeChatLanguageCode("Nigerian Pidgin")).toBe("pcm");
    expect(normalizeChatLanguageCode("klingon")).toBe("");
  });

  it("supports all 7 Gemini languages and excludes Nigerian Pidgin", () => {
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
      "Yorùbá",
    ]) {
      expect(isGeminiChatLanguageSupported(lang)).toBe(true);
    }
    for (const lang of ["pcm", "Pidgin", "Nigerian Pidgin", "klingon", ""]) {
      expect(isGeminiChatLanguageSupported(lang)).toBe(false);
    }
  });

  it("converts ChatMessage[] into Vertex AI systemInstruction + contents", () => {
    const payload = toVertexChatPayload(
      [
        { role: "system", content: "You are a storyteller." },
        { role: "system", content: "Answer in Yoruba." },
        { role: "user", content: "Who is Dodo?" },
        { role: "assistant", content: "Dodo is a feared creature." },
        { role: "user", content: "Who defeats it?" },
      ],
      512,
    );
    expect(payload).toEqual({
      systemInstruction: { parts: [{ text: "You are a storyteller.\n\nAnswer in Yoruba." }] },
      contents: [
        { role: "user", parts: [{ text: "Who is Dodo?" }] },
        { role: "model", parts: [{ text: "Dodo is a feared creature." }] },
        { role: "user", parts: [{ text: "Who defeats it?" }] },
      ],
      generationConfig: { maxOutputTokens: 512 },
    });
  });
});

describe("VertexGeminiChatClient", () => {
  it("calls Vertex AI with ADC Bearer token and extracts text parts", async () => {
    const seen: { url: string; init: RequestInit }[] = [];
    const fetchImpl = (async (url: string | URL, init: RequestInit) => {
      seen.push({ url: String(url), init });
      return new Response(
        JSON.stringify({
          candidates: [
            {
              content: {
                parts: [{ text: "Dodo is a creature. " }, { text: "Everyone fears it." }],
              },
            },
          ],
        }),
        { status: 200 },
      );
    }) as typeof fetch;

    const client = new VertexGeminiChatClient({
      region: "us-central1",
      projectId: "demo-project",
      getAccessToken: async () => "adc-token-456",
      fetchImpl,
    });

    const res = await client.generate({
      messages: [
        { role: "system", content: "Be concise." },
        { role: "user", content: "Who is Dodo?" },
      ],
      maxTokens: 256,
      model: GEMINI_FLASH_LITE_CHAT,
      timeoutMs: 5_000,
    });

    expect(seen).toHaveLength(1);
    expect(seen[0].url).toBe(
      "https://us-central1-aiplatform.googleapis.com/v1/projects/demo-project/locations/us-central1/publishers/google/models/gemini-3.5-flash-lite:generateContent",
    );
    expect((seen[0].init.headers as Record<string, string>).authorization).toBe("Bearer adc-token-456");
    expect(JSON.parse(String(seen[0].init.body))).toEqual({
      systemInstruction: { parts: [{ text: "Be concise." }] },
      contents: [{ role: "user", parts: [{ text: "Who is Dodo?" }] }],
      generationConfig: { maxOutputTokens: 256 },
    });
    expect(res).toEqual({
      content: "Dodo is a creature. Everyone fears it.",
      route: { provider: "google", model: GEMINI_FLASH_LITE_CHAT },
    });
  });

  it("treats empty or whitespace-only text as a retryable failure", async () => {
    const client = new VertexGeminiChatClient({
      projectId: "demo-project",
      getAccessToken: async () => "adc-token",
      fetchImpl: (async () =>
        new Response(JSON.stringify({ candidates: [{ content: { parts: [{ text: "   \n  " }] } }] }), {
          status: 200,
        })) as typeof fetch,
    });

    await expect(
      client.generate({
        messages: [{ role: "user", content: "Hi" }],
        maxTokens: 128,
        model: GEMINI_FLASH_CHAT,
        timeoutMs: 6_000,
      }),
    ).rejects.toMatchObject({ code: "upstream", status: 502 });
  });
});

describe("/hypa/chat Tiers 2 -> 5 fallback chain", () => {
  function fakeGemini(
    handler: (
      req: GeminiChatRequest,
    ) => Promise<ReturnType<GeminiChatApi["generate"]> extends Promise<infer R> ? R : never>,
  ) {
    const seen: GeminiChatRequest[] = [];
    const api: GeminiChatApi = {
      generate: async (req) => {
        seen.push(req);
        return handler(req);
      },
    };
    return { seen, api };
  }

  const baseBody = {
    language: "Yoruba",
    messages: [{ role: "user", content: "Ta ni Dodo?" }],
  };

  it("uses Tier 2 (flash-lite) first for supported languages without touching Tiers 3-5", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async (req) => ({
      content: "Dodo jẹ́ ẹ̀dá tí gbogbo ìlú ń bẹ̀rù.",
      route: { provider: "google", model: req.model },
    }));

    const r = await handleRequest(request("/hypa/chat", baseBody), deps({ hypa, geminiChat: gemini.api }));

    expect(r.status).toBe(200);
    expect(gemini.seen).toHaveLength(1);
    expect(gemini.seen[0]).toMatchObject({
      model: GEMINI_FLASH_LITE_CHAT,
      timeoutMs: CHAT_TIER_TIMEOUT_MS.flashLite,
    });
    expect(hypa.calls).toEqual([]);
    expect(r.body).toMatchObject({
      content: "Dodo jẹ́ ẹ̀dá tí gbogbo ìlú ń bẹ̀rù.",
      text: "Dodo jẹ́ ẹ̀dá tí gbogbo ìlú ń bẹ̀rù.",
      model: GEMINI_FLASH_LITE_CHAT,
      route: { provider: "google", model: GEMINI_FLASH_LITE_CHAT },
    });
  });

  it("falls back flash-lite -> flash -> pro -> hypa with per-tier timeouts", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async (req) => {
      if (req.model === GEMINI_FLASH_LITE_CHAT)
        throw new ProxyError("upstream", 504, "timeout", { reason: "timeout", retryable: true });
      if (req.model === GEMINI_FLASH_CHAT) return { content: "   ", route: { provider: "google", model: req.model } };
      if (req.model === GEMINI_PRO_CHAT) throw new Error("Vertex 503");
      throw new Error("unexpected");
    });

    const r = await handleRequest(request("/hypa/chat", baseBody), deps({ hypa, geminiChat: gemini.api }));

    expect(r.status).toBe(200);
    expect(gemini.seen.map((s) => [s.model, s.timeoutMs])).toEqual([
      [GEMINI_FLASH_LITE_CHAT, CHAT_TIER_TIMEOUT_MS.flashLite],
      [GEMINI_FLASH_CHAT, CHAT_TIER_TIMEOUT_MS.flash],
      [GEMINI_PRO_CHAT, CHAT_TIER_TIMEOUT_MS.pro],
    ]);
    expect(hypa.calls).toEqual(["chat"]);
    expect(r.body).toMatchObject({
      content: "Ẹ n lẹ́",
      text: "Ẹ n lẹ́",
      model: "muse",
      route: { provider: "meta", model: "muse" },
    });
  });

  it("stops at Tier 3 (flash) or Tier 4 (pro) when that tier succeeds", async () => {
    const hypa = fakeHypa();
    const geminiPro = fakeGemini(async (req) => {
      if (req.model !== GEMINI_PRO_CHAT) throw new Error("tier failed");
      return { content: "Pro answer.", route: { provider: "google", model: req.model } };
    });

    const r = await handleRequest(
      request("/hypa/chat", { language: "Igbo", messages: [{ role: "user", content: "Kedu?" }] }),
      deps({ hypa, geminiChat: geminiPro.api }),
    );
    expect(r.status).toBe(200);
    expect(geminiPro.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_LITE_CHAT, GEMINI_FLASH_CHAT, GEMINI_PRO_CHAT]);
    expect(hypa.calls).toEqual([]);
    expect(r.body).toMatchObject({
      content: "Pro answer.",
      model: GEMINI_PRO_CHAT,
      route: { provider: "google", model: GEMINI_PRO_CHAT },
    });
  });

  it("skips Tiers 2-4 immediately for Nigerian Pidgin (pcm / Pidgin) and goes straight to Tier 5 (Hypa)", async () => {
    const hypa = fakeHypa();
    const gemini = fakeGemini(async () => {
      throw new Error("should never be called for Pidgin");
    });

    for (const language of ["pcm", "Pidgin", "Nigerian Pidgin"]) {
      const r = await handleRequest(
        request("/hypa/chat", { language, messages: [{ role: "user", content: "Who be Dodo?" }] }),
        deps({ hypa, geminiChat: gemini.api }),
      );
      expect(r.status).toBe(200);
      expect(r.body).toMatchObject({ route: { provider: "meta", model: "muse" } });
    }
    expect(gemini.seen).toHaveLength(0);
    expect(hypa.calls).toEqual(["chat", "chat", "chat"]);
  });

  it("falls back seamlessly to Tier 5 (Hypa) when Vertex AI ADC is unavailable (local emulator)", async () => {
    const hypa = fakeHypa();
    const vertexWithoutAdc = new VertexGeminiChatClient({
      projectId: "demo-project",
      getAccessToken: async () => {
        throw new Error("Could not load the default credentials");
      },
    });

    const r = await handleRequest(
      request("/hypa/chat", { language: "en", messages: [{ role: "user", content: "Who is Dodo?" }] }),
      deps({ hypa, geminiChat: vertexWithoutAdc }),
    );

    expect(r.status).toBe(200);
    expect(hypa.calls).toEqual(["chat"]);
    expect(r.body).toMatchObject({ content: "Ẹ n lẹ́", route: { provider: "meta", model: "muse" } });
  });

  it("honors explicit non-Gemini pins directly and starts Gemini pins at the requested tier with fallback", async () => {
    const seenHypaModels: (string | undefined)[] = [];
    const hypa = fakeHypa({
      chat: async (i) => {
        seenHypaModels.push(i.model);
        return { content: "Hypa answer", route: { provider: "meta", model: i.model ?? "auto" } };
      },
    });
    const gemini = fakeGemini(async () => {
      throw new Error("gemini down");
    });

    const nonGemini = await handleRequest(
      request("/hypa/chat", { ...baseBody, model: "meta/muse-wonder-1.0" }),
      deps({ hypa, geminiChat: gemini.api }),
    );
    expect(nonGemini.status).toBe(200);
    expect(gemini.seen).toHaveLength(0);
    expect(seenHypaModels).toEqual(["meta/muse-wonder-1.0"]);

    const flashPin = await handleRequest(
      request("/hypa/chat", { ...baseBody, model: "google/gemini-3.5-flash" }),
      deps({ hypa, geminiChat: gemini.api }),
    );
    expect(flashPin.status).toBe(200);
    expect(gemini.seen.map((s) => s.model)).toEqual([GEMINI_FLASH_CHAT, GEMINI_PRO_CHAT]);
    expect(seenHypaModels).toEqual(["meta/muse-wonder-1.0", undefined]);

    gemini.seen.length = 0;
    const proPin = await handleRequest(
      request("/hypa/chat", { ...baseBody, model: "google/gemini-3.1-pro" }),
      deps({ hypa, geminiChat: gemini.api }),
    );
    expect(proPin.status).toBe(200);
    expect(gemini.seen.map((s) => s.model)).toEqual([GEMINI_PRO_CHAT]);
  });

  it("gives each Hypa fallback model its own bounded per-model timeout so a slow first model fails over", async () => {
    const seenModels: string[] = [];
    const signals: (AbortSignal | null | undefined)[] = [];
    const sse = (o: unknown) => `event: message\ndata: ${JSON.stringify(o)}\n\n`;
    const hypa = new HypaHttpClient({
      baseUrl: "https://hypa.test",
      apiKey: () => "KEY-TEST",
      fetchImpl: (async (_url: string | URL, init?: RequestInit) => {
        const body = JSON.parse(String(init?.body));
        seenModels.push(`${body.provider}/${body.model}`);
        signals.push(init?.signal);
        if (body.model.includes("Muse-Spark")) {
          throw Object.assign(new Error("timed out"), { name: "TimeoutError" });
        }
        return new Response(sse({ choices: [{ message: { content: "Second model answered!" } }], model: body.model }), {
          status: 200,
        });
      }) as typeof fetch,
    });

    const out = await hypa.chat({
      messages: [{ role: "user", content: "Who is Dodo?" }],
      maxTokens: 256,
    });

    expect(out.content).toBe("Second model answered!");
    expect(seenModels).toEqual([
      "meta/meta-models/Muse-Spark-Open-816B-A42B:baseten",
      "google/gemini-3.5-flash",
    ]);
    expect(signals[0]).not.toBe(signals[1]);
  });

  it("refunds quota if all tiers (2-5) fail", async () => {
    const hypa = fakeHypa({
      chat: async () => {
        throw new ProxyError("upstream", 502, "down", { reason: "unavailable" });
      },
    });
    const gemini = fakeGemini(async () => {
      throw new Error("gemini down");
    });
    const warn = vi.fn();
    const d = deps({ hypa, geminiChat: gemini.api, log: { info: vi.fn(), warn, error: vi.fn() } });

    const r = await handleRequest(request("/hypa/chat", baseBody), d);
    expect(r.status).toBe(502);
    expect(warn).toHaveBeenCalledTimes(4); // 3 Gemini tier warnings + 1 handler rejection warning
    expect(d.quota.users.get("user-1")).toEqual({ seconds: 0, requests: 0 });
    expect(d.quota.global).toEqual({ seconds: 0, requests: 0 });
  });
});

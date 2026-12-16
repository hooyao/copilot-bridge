import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { dirname, join } from "node:path";
import { pathToFileURL } from "node:url";

// Use the installed runtime, in-memory credentials and synthetic HTTP replies.
// Never read the operator's auth or settings.
const [extension, packageDirectory] = process.argv.slice(2);
assert.ok(extension && packageDirectory, "Usage: node PiProviderContract.mjs <generated-extension.ts> <pi-package-directory>");
const root = pathToFileURL(packageDirectory.replace(/[\\/]$/, "") + "/").href;
const { loadExtensions } = await import(root + "dist/core/extensions/loader.js");
const { ModelRuntime } = await import(root + "dist/core/model-runtime.js");
const { ModelRegistry } = await import(root + "dist/core/model-registry.js");
const { AuthStorage } = await import(root + "dist/core/auth-storage.js");
const source = await readFile(extension, "utf8");
const url = source.match(/const url = "([^"]+)";/)?.[1];
assert.ok(url, "The extension must discover its local catalog dynamically");
const origin = new URL(url).origin;
const apis = ["openai-responses", "anthropic-messages", "google-generative-ai", "openai-completions"];
const initial = { models: apis.map((api, i) => ({
  id: "contract-" + i, name: "Contract " + api, api,
  baseUrl: origin + ["/openai", "/claude", "/gemini/v1beta", "/openai"][i],
  contextWindow: 123456 + i, maxTokens: 2345 + i, reasoning: i !== 3,
  input: ["text"], compat: { supportsStrictMode: false },
  cost: { input: 0, output: 0, cacheRead: 0, cacheWrite: 0 },
  thinkingLevelMap: { off: null, low: "low", high: "high", max: null },
})) };
let next = structuredClone(initial), failure = false, calls = 0;
const originalFetch = globalThis.fetch;
globalThis.fetch = async (target, options) => {
  assert.equal(target, url);
  assert.equal(options.redirect, "error");
  calls++;
  options.signal.throwIfAborted();
  if (failure) throw new Error("Synthetic catalog failure");
  return new Response(JSON.stringify(next));
};
const directory = dirname(extension);
try {
  const loaded = await loadExtensions([extension], directory);
  assert.deepEqual(loaded.errors, []);
  const provider = loaded.runtime.pendingNativeProviderRegistrations.find(x => x.provider.id === "copilot-bridge")?.provider;
  assert.ok(provider, "Bridge must register a native Provider, avoiding Pi's legacy saved-key fallback");
  const expected = initial.models.map(model => ({ ...model, provider: "copilot-bridge" }));
  assert.deepEqual(provider.getModels(), expected, "Every model field must survive startup registration");
  const signal = new AbortController().signal;
  for (const credential of [undefined, { type: "api_key", key: "" }, { type: "api_key", key: "synthetic-other-key" }]) {
    assert.equal((await provider.auth.apiKey.check({ credential, signal })).type, "api_key");
    const resolved = await provider.auth.apiKey.resolve({ credential, signal });
    assert.equal(resolved.auth.apiKey, "copilot-bridge-local");
    assert.equal(resolved.auth.headers, undefined);
  }
  for (const key of [undefined, "", "synthetic-other-key"]) {
    const credentials = AuthStorage.inMemory(key === undefined ? {} : { "copilot-bridge": { type: "api_key", key } });
    const runtime = await ModelRuntime.create({ credentials, modelsPath: null,
      modelsStorePath: join(directory, "store-" + String(key?.length)), refreshOnCreate: false });
    runtime.registerNativeProvider(provider);
    await runtime.refresh({ allowNetwork: false });
    // Await the authoritative auth pass before reading the synchronous facade.
    const available = (await runtime.getAvailable()).filter(m => m.provider === "copilot-bridge");
    assert.deepEqual(available, expected, "Saved empty key must not hide bridge models");
    const facade = new ModelRegistry(runtime);
    assert.equal(facade.getAvailable().filter(m => m.provider === "copilot-bridge").length, 4);
    assert.equal(facade.hasConfiguredAuth(available[0]), true);
    assert.equal(runtime.getError(), undefined);
    assert.equal((await runtime.getAuth("copilot-bridge")).auth.apiKey, "copilot-bridge-local");
  }
  const context = (extra = {}) => ({ allowNetwork: true, force: true, signal,
    publish: async publication => { publication.update?.(); return true; }, ...extra });
  const before = calls;
  await provider.refreshModels(context({ allowNetwork: false }));
  await provider.refreshModels(context({ force: false }));
  assert.equal(calls, before, "Cache-only and recent automatic refreshes must not fetch");
  next.models[0].name = "Refreshed";
  await provider.refreshModels(context());
  assert.equal(provider.getModels()[0].name, "Refreshed");
  const good = provider.getModels();
  failure = true;
  await assert.rejects(provider.refreshModels(context()), /Synthetic catalog failure/);
  assert.equal(provider.getModels(), good);
  failure = false;
  next = structuredClone(initial);
  next.models[0].baseUrl = "https://alternate.invalid/openai";
  await assert.rejects(provider.refreshModels(context()), /Invalid model catalog/);
  assert.equal(provider.getModels(), good);
  next = structuredClone(initial);
  const aborted = new AbortController(); aborted.abort();
  await assert.rejects(provider.refreshModels(context({ signal: aborted.signal })));
  assert.equal(provider.getModels(), good);
  await provider.refreshModels(context({ publish: async () => false }));
  assert.equal(provider.getModels(), good, "Rejected generation must not mutate last good models");
  await provider.refreshModels(context());
  assert.deepEqual(provider.getModels(), expected, "A retry must recover the catalog");
  console.log(JSON.stringify({ verdict: "PASS", models: 4, credentialCases: 3,
    checks: ["native registration", "runtime and facade availability", "credential independence",
      "per-model field fidelity", "cache-only refresh", "forced refresh", "failed refresh retention",
      "origin validation", "abort retention", "rejected generation retention", "retry recovery"] }));
} finally {
  globalThis.fetch = originalFetch;
}

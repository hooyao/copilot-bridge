import { lazyStream, type Api, type Model, type Provider } from "@earendil-works/pi-ai";
import { getApiProvider } from "@earendil-works/pi-ai/compat";
import type { ExtensionAPI, ExtensionUIContext } from "@earendil-works/pi-coding-agent";

export default async function (pi: ExtensionAPI) {
  const id = "copilot-bridge";
  const url = "__CATALOG_URL__";
  const localKey = "copilot-bridge-local";
  let models: Model<Api>[] = [];
  let refreshedAt = 0;
  let warning = "";
  let ui: ExtensionUIContext | undefined;

  function report(message: string) {
    if (message === warning) return;
    warning = message;
    ui?.setStatus("copilot-bridge", warning || undefined);
    if (warning && !ui) console.error(warning);
  }

  async function fetchModels(signal: AbortSignal): Promise<Model<Api>[]> {
    let status = 0;
    try {
      const response = await fetch(url, {
        signal: AbortSignal.any([signal, AbortSignal.timeout(20_000)]),
        redirect: "error",
      });
      status = response.status;
      if (!response.ok) throw new Error("HTTP " + response.status);
      const catalog = await response.json();
      if (!Array.isArray(catalog.models) || catalog.models.some(
        (model: Model<Api>) => !model.id || !model.api || !model.baseUrl ||
          new URL(model.baseUrl).origin !== new URL(url).origin
      )) throw new Error("Invalid model catalog");
      signal.throwIfAborted();
      return catalog.models.map((model: Model<Api>) => ({ ...model, provider: id }));
    } catch (error) {
      if (!signal.aborted) {
        const hint = status === 404 ? "Update or restart the bridge on this port."
          : status === 503 ? "Check the bridge's Copilot login and connection."
          : status === 200 ? "Invalid catalog. Check the bridge version."
          : "Check that the bridge is running on this port.";
        report("Copilot Bridge: " + url + (status ? " (HTTP " + status + ")" : "") + ". " + hint);
      }
      throw error;
    }
  }

  function publishModels(next: Model<Api>[]) {
    models = next;
    refreshedAt = Date.now();
    report(models.length ? "" : "Copilot Bridge: " + url + " returned no selectable models. Check the bridge account.");
  }

  // Seed startup selection and --list-models, including saved defaults.
  // Stay registered when the bridge is offline so /model can retry later.
  try {
    publishModels(await fetchModels(new AbortController().signal));
  } catch {
    // Avoid repeating a slow failed fetch during startup; forced refresh retries.
    refreshedAt = Date.now();
  }
  const provider: Provider = {
    id,
    name: "Copilot Bridge (no API key needed)",
    baseUrl: "__OPENAI_URL__",
    // The local bridge authenticates to Copilot. Pi's saved key must never hide
    // this provider or replace its non-secret local placeholder.
    auth: {
      apiKey: {
        name: "Local bridge (no API key required)",
        login: async () => ({ type: "api_key", key: localKey }),
        check: async ({ signal }) => {
          signal.throwIfAborted();
          return { type: "api_key", source: "local bridge" };
        },
        resolve: async ({ signal }) => {
          signal.throwIfAborted();
          return { auth: { apiKey: localKey }, source: "local bridge" };
        },
      },
    },
    getModels: () => models,
    async refreshModels(context) {
      if (!context.allowNetwork || (!context.force && Date.now() - refreshedAt < 2000)) return;
      const next = await fetchModels(context.signal);
      // Only a current generation may mutate the last successful catalog.
      await context.publish({ update: () => publishModels(next) });
    },
    stream: (model, context, options) => lazyStream(model, async () => {
      const api = getApiProvider(model.api);
      if (!api) throw new Error("No API provider registered for api: " + model.api);
      return api.stream(model, context, options);
    }, undefined, options?.signal),
    streamSimple: (model, context, options) => lazyStream(model, async () => {
      const api = getApiProvider(model.api);
      if (!api) throw new Error("No API provider registered for api: " + model.api);
      return api.streamSimple(model, context, options);
    }, undefined, options?.signal),
  };
  pi.registerProvider(provider);

  // Pi 1.5 derives VALIDATED from the Gemini ID even with supportsStrictMode=false.
  // Copilot Interactions only supports automatic tool selection.
  pi.on("before_provider_request", ({ payload }, ctx) => {
    if (ctx.model?.provider !== "copilot-bridge" || ctx.model.api !== "google-generative-ai") return;
    const request = payload as { config?: { toolConfig?: { functionCallingConfig?: { mode?: string } } } };
    const calling = request?.config?.toolConfig?.functionCallingConfig;
    if (calling?.mode === "VALIDATED") calling.mode = "AUTO";
  });

  pi.on("session_start", (_event, ctx) => {
    if (!ctx.hasUI) return;
    ui = ctx.ui;
    ui.setStatus("copilot-bridge", warning || undefined);
  });
  pi.on("session_shutdown", () => {
    ui = undefined;
  });
}

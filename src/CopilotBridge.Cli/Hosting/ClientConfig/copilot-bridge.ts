import type { ExtensionAPI, ExtensionUIContext, ProviderModelConfig } from "@earendil-works/pi-coding-agent";

export default async function (pi: ExtensionAPI) {
  const url = "__CATALOG_URL__";
  const models: ProviderModelConfig[] = [];
  let refreshedAt = 0;
  let warning = "";
  let ui: ExtensionUIContext | undefined;

  function report(message: string) {
    if (message === warning) return;
    warning = message;
    ui?.setStatus("copilot-bridge", warning || undefined);
    if (warning && !ui) console.error(warning);
  }

  async function refreshModels({ signal }: { signal: AbortSignal }) {
    // Pi requests the same catalog several times during startup.
    if (Date.now() - refreshedAt < 2000) return models;
    let status = 0;
    try {
      const response = await fetch(url, {
        signal: AbortSignal.any([signal, AbortSignal.timeout(8000)]),
        redirect: "error",
      });
      status = response.status;
      if (!response.ok) throw new Error("HTTP " + response.status);
      const catalog = await response.json();
      if (!Array.isArray(catalog.models) || catalog.models.some(
        (model: ProviderModelConfig) => !model.baseUrl || new URL(model.baseUrl).origin !== new URL(url).origin
      )) throw new Error("Invalid model catalog");
      signal.throwIfAborted();
      // Pi rebuilds providers from the registered array on refresh. Keep that
      // snapshot current so a later failed refresh retains the last good list.
      models.splice(0, models.length, ...catalog.models);
      refreshedAt = Date.now();
      report(models.length ? "" : "Copilot Bridge: " + url + " returned no selectable models. Check the bridge account.");
      return models;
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

  // Seed the synchronous snapshot used for saved defaults and explicit --model.
  // Keep the provider registered even if the bridge starts after Pi.
  try {
    await refreshModels({ signal: new AbortController().signal });
  } catch {
    // The warning is reported above. Avoid repeating a slow failed fetch during startup.
    refreshedAt = Date.now();
  }
  pi.registerProvider("copilot-bridge", {
    // Pi also lists key-based providers under /login, even when already configured.
    name: "Copilot Bridge (no API key needed)",
    baseUrl: "__OPENAI_URL__",
    apiKey: "copilot-bridge-local",
    models,
    refreshModels,
  });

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

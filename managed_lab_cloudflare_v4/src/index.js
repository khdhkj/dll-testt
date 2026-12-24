import { DurableObject } from "cloudflare:workers";

const CONTAINER_PORT = 8080;
const HEALTH_PATH = "/api/health";
const API_KEY_HEADER = "X-Api-Key";

export class ManagedLabBackend extends DurableObject {
  starting;

  constructor(ctx, env) {
    super(ctx, env);
    this.container = ctx.container;
  }

  async fetch(request) {
    this.starting ??= this.startAndWaitForPort().finally(() => {
      this.starting = undefined;
    });
    await this.starting;

    const url = new URL(request.url);
    url.protocol = "http:";
    url.host = "container";
    const forwarded = new Request(url, request);
    forwarded.headers.delete("host");
    return this.container.getTcpPort(CONTAINER_PORT).fetch(forwarded);
  }

  async startAndWaitForPort() {
    const container = this.container;
    if (!container.running) {
      container.start({
        image: container.images.base,
        instance: "lite",
        enableInternet: false
      });
    }
    await container.setInactivityTimeout(30 * 60 * 1000);

    const port = container.getTcpPort(CONTAINER_PORT);
    let lastError;
    for (let attempt = 0; attempt < 100; attempt++) {
      try {
        const response = await port.fetch(`http://container${HEALTH_PATH}`, {
          signal: AbortSignal.timeout(1500)
        });
        await response.body?.cancel();
        if (!response.ok) throw new Error(`Health check returned ${response.status}`);
        return;
      } catch (error) {
        lastError = error;
        await scheduler.wait(300);
      }
    }
    throw new Error("Managed Lab .NET container did not become ready.", { cause: lastError });
  }
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (url.pathname === "/api" || url.pathname.startsWith("/api/")) {
      // The decompiler API key is stored as a Worker secret, never in source code.
      if (url.pathname.startsWith("/api/inspect/") || url.pathname.startsWith("/api/decompile/")) {
        const expected = env.DECOMPILER_API_KEY || "";
        const supplied = request.headers.get(API_KEY_HEADER) || "";
        if (!expected || supplied !== expected) {
          return Response.json({ error: "API 키가 올바르지 않습니다. Cloudflare Worker secret 설정을 확인하세요." }, { status: 401 });
        }
      }
      return env.BACKEND.getByName("managed-lab-primary").fetch(request);
    }
    return env.ASSETS.fetch(request);
  }
};

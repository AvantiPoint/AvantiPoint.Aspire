// The browser hostname is behind Access. This independent hostname can only
// reach the Dashboard's authenticated OTLP handler, over a Worker service binding.
export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (url.protocol !== "https:" || url.host !== env.OTLP_HOST ||
        request.method !== "POST" || !/^\/v1\/(?:logs|metrics|traces)$/.test(url.pathname) || url.search) {
      return new Response(null, { status: 404 });
    }
    return env.TARGET.fetch(request);
  }
};

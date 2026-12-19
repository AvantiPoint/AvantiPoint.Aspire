// Keep the static site's direct request to Azure independent of this edge probe.
// Use the API's request ID to find the same operation in both services' logs.
const azureOrigin = /^https:\/\/[a-z0-9-]+(?:\.[a-z0-9-]+)+\.azurecontainerapps\.io$/;
const requestId = /^[0-9A-V]{13}:[0-9A-F]{8}$/;

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    if (url.pathname !== '/api/status' || url.search) return new Response(null, { status: 404 });
    if (request.method !== 'GET') return new Response(null, { status: 405, headers: { Allow: 'GET' } });
    if (!azureOrigin.test(env.API_ORIGIN)) return new Response(null, { status: 503 });

    try {
      // Start a new request. Never forward caller headers, cookies, query parameters or bodies.
      const response = await fetch(`${env.API_ORIGIN}/api/status`, { redirect: 'manual' });
      if (response.status === 200) {
        const data = await response.json();
        if (data.service === 'Hybrid.Api' && typeof data.requestId === 'string' && requestId.test(data.requestId)) {
          const result = { service: 'Hybrid.Api', requestId: data.requestId };
          console.log({ message: `Hybrid edge probe reached Azure ${result.requestId}`, ...result });
          return Response.json(result, { headers: { 'Cache-Control': 'no-store' } });
        }
      }
    } catch {
      // Do not log upstream errors or response bodies.
    }
    console.warn({ message: 'Hybrid edge probe failed' });
    return new Response(null, { status: 502 });
  }
};

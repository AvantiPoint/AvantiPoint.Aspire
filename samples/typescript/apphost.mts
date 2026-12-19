if (process.env.CLOUDFLARE_INTEROP_TEST === "1") {
    await import("./validate.mjs");
}

import { createBuilder } from './.aspire/modules/aspire.mjs';

if (process.env.CLOUDFLARE_PUBLISH_TEST === '1') {
    await import('./publishing.mjs');
} else {
    const builder = await createBuilder();
    const cloudflare = await builder.addCloudflareEnvironment();
    await cloudflare.configureDashboard(async options => {
        await options.applicationName.set('cloudflare-typescript');
        await options.environmentName.set('demo');
    });
    const database = await cloudflare.addD1DatabaseInEnvironment('database').runAsEmulator();
    await cloudflare.addKvNamespaceInEnvironment('cache').runAsEmulator();
    await cloudflare.addQueueInEnvironment('queue').runAsEmulator();
    await cloudflare.addVectorizeIndexInEnvironment('vectors', 384).runAsEmulator();

    console.log(`Cloudflare D1 resource: ${await database.getResourceName()}`);
    await builder.build().run();
}

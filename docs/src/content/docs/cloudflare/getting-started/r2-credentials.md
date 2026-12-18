---
title: "R2 S3 Credentials"
description: "Configure R2 S3 access keys for application data access and understand how they differ from Cloudflare provisioning API tokens."
---


R2 has **two** kinds of credentials, and it's important not to confuse them:

| Credential | Used by | Purpose |
| --- | --- | --- |
| **API token** (Bearer) | The integration + `wrangler` | *Provisioning* — creating buckets, deploying. See [API Tokens](../api-tokens/). |
| **R2 S3 credentials** (Access Key ID + Secret Access Key) | Your application at runtime | *Data access* — reading/writing objects over the S3-compatible API. |

This page covers the second kind.

## When you need them

- **Local dev with `.RunAsEmulator()`:** **Never.** The MinIO emulator supplies its own local credentials automatically.
- **Local run against real R2** — Supply `R2_ACCESS_KEY_ID` and `R2_SECRET_ACCESS_KEY` to the AppHost when running without `.RunAsEmulator()`.
- **Deployed Cloudflare Container** — Store the production connection string as a Worker secret. Exporting S3 keys in the deployment shell alone leaves the container without credentials.

## Create R2 S3 credentials

1. In the dashboard, open **R2 Object Storage**.
2. Next to **API Tokens** (in *Account details*), select **Manage** → **Create API Token**.
3. Choose a **permission** level:
   - **Object Read & Write** — typical for an app that reads/writes objects in specific buckets.
   - **Admin Read & Write** — also create/delete buckets (more than an app usually needs).
4. Optionally scope the token to **specific buckets**.
5. Create it and copy the **Access Key ID** and **Secret Access Key** — shown once.

You'll also see the **S3 endpoint**:

```
https://<ACCOUNT_ID>.r2.cloudflarestorage.com
```

## Configure the Worker secret

For a service that references a resource named `uploads`, create a [Worker secret](../../guides/containers/#environment--configuration) named `ConnectionStrings__uploads`. Replace the placeholders in this single-line value with the account ID, S3 credentials and actual bucket name. The resource name determines the setting name even if you set a different physical bucket name.

```text
Endpoint=https://<account-id>.r2.cloudflarestorage.com;AccessKey=<access-key-id>;SecretKey=<secret-access-key>;Bucket=<bucket-name>;Region=auto
```

Enter the value directly into the secret prompt or dashboard. Keep it out of source control, command history and build logs.

## How the client uses them

The [`AvantiPoint.Aspire.Cloudflare.R2`](../../guides/r2/) client registers an `IAmazonS3` configured for R2. It reads the same named connection string from the AppHost during local runs and from the Worker binding in a deployed container.

```csharp
builder.AddR2Client("uploads");   // inject IAmazonS3 anywhere
```

:::tip
Least privilege: give the app **Object Read & Write** scoped to just the buckets it uses. Reserve bucket creation/deletion for the provisioning API token.
:::

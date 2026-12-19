---
title: "Integration Overview"
description: "Learn how AvantiPoint Aspire pairs hosting and .NET client packages, supports local emulators, and provisions Cloudflare resources during deployment."
---


**AvantiPoint Aspire** is a family of integrations for [Aspire](https://aspire.dev) by AvantiPoint. Each integration plugs into Aspire's model and `aspire run` / `aspire deploy` pipeline so you can provision and deploy real cloud resources.

The packages share a few conventions, so once you've learned one integration the others feel familiar:

- **Hosting and client pairing** — a hosting package models and provisions a resource in your AppHost. A matching client package reads its connection string from Aspire during local runs or from a [Worker secret](../cloudflare/guides/containers/#environment--configuration) in deployed containers.
- **`RunAsEmulator()`** — resources target the **real** service by default (in run and deploy); call `.RunAsEmulator()` for a credential-free local dev loop backed by an emulator.
- **Deploy-time configuration** — values that should be absent in dev but required at deploy (tokens, hostnames, production connection strings) are modeled with [deployment parameters](../extensions/deployment-parameters/).

## Integrations

| Integration | Status | What it does |
| --- | --- | --- |
| **[Cloudflare](../cloudflare/getting-started/introduction/)** | Available | Provision and deploy to Cloudflare — R2, D1, AI, Vectorize, KV, Queues, Workers, Containers, Pages, Hyperdrive, and custom domains. |

The [Aspire Dashboard on Cloudflare](../cloudflare/dashboard/deployment/) is enabled by default for deployment. It has its own access controls, resource inventory and telemetry endpoint. Local runs keep the standard Aspire Dashboard.

## Shared building blocks

- **[Deployment parameters](../extensions/deployment-parameters/)** (`AvantiPoint.Aspire.Hosting.Extensions`) — `AddDeploymentParameter`, a provider-agnostic helper for parameters that are required at deploy but optional in local development.

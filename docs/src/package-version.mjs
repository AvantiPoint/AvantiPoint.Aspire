// Offline builds use the last known release. Pages supplies the verified NuGet version.
export const packageVersion = process.env.AVANTIPOINT_PACKAGE_VERSION ?? '17.0.30';

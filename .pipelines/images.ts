// Exact tags: step pods pull IfNotPresent, so a floating tag stays at whatever the node cached first.
export const DOTNET_SDK = 'mcr.microsoft.com/dotnet/sdk:11.0.101-resolute';
export const DOTNET_AOT_SDK = 'mcr.microsoft.com/dotnet/sdk:11.0.101-resolute-aot';
export const CRANE_IMAGE =
  'gcr.io/go-containerregistry/crane/debug:v0.22.1@sha256:e78770b31258a3846f878036d9c1f63fbe4c871f9f56990bf77fd95c013e3c1b';
export const HELM_IMAGE =
  'alpine/helm:4.3.3@sha256:7a67b35df96f2ebc295072d4748a82853224c8ea70eed5aaddc107482d0589ba';

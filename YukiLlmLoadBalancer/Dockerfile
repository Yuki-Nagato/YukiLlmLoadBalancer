# Build from the repository root: docker build -f YukiLlmLoadBalancer/Dockerfile -t yukillmloadbalancer .

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
RUN mkdir data && chown "$APP_UID" data
USER $APP_UID
EXPOSE 8080

# Runs on the platform of the build computer, because the SDK does not work reliably in emulation
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src
COPY YukiLlmLoadBalancer/YukiLlmLoadBalancer.csproj YukiLlmLoadBalancer/
RUN dotnet restore YukiLlmLoadBalancer/YukiLlmLoadBalancer.csproj -a $TARGETARCH
COPY YukiLlmLoadBalancer/ YukiLlmLoadBalancer/
RUN dotnet publish YukiLlmLoadBalancer/YukiLlmLoadBalancer.csproj -c Release -a $TARGETARCH -o /publish --no-restore -p:UseAppHost=false

FROM base
# Connects the image on ghcr.io with the repository
LABEL org.opencontainers.image.source=https://github.com/Yuki-Nagato/YukiLlmLoadBalancer
COPY LICENSE.txt THIRD-PARTY-NOTICES.md ./
COPY --from=build /publish .
ENTRYPOINT ["dotnet", "YukiLlmLoadBalancer.dll"]

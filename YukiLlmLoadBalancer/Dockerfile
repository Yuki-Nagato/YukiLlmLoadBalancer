# Build from the repository root: docker build -f YukiLlmLoadBalancer/Dockerfile -t yuki-llm-load-balancer .

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
WORKDIR /app
RUN mkdir data && chown "$APP_UID" data
USER $APP_UID
EXPOSE 8080

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY YukiLlmLoadBalancer/YukiLlmLoadBalancer.csproj YukiLlmLoadBalancer/
RUN dotnet restore YukiLlmLoadBalancer/YukiLlmLoadBalancer.csproj
COPY YukiLlmLoadBalancer/ YukiLlmLoadBalancer/
RUN dotnet publish YukiLlmLoadBalancer/YukiLlmLoadBalancer.csproj -c Release -o /publish --no-restore -p:UseAppHost=false

FROM base
COPY --from=build /publish .
ENTRYPOINT ["dotnet", "YukiLlmLoadBalancer.dll"]

# syntax=docker/dockerfile:1
# Control Plane image (Forge.Api). Build context: repository root.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json .editorconfig ./
COPY contracts/ contracts/
COPY control-plane/ control-plane/
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet publish control-plane/src/Forge.Api/Forge.Api.csproj -c Release -o /app --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
# curl is used by the container health check.
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/*
# Artifact directory (F008), owned by the application user: a named volume mounted here starts with this owner.
RUN mkdir -p /var/lib/forge/artifacts && chown "$APP_UID" /var/lib/forge/artifacts
WORKDIR /app
COPY --from=build /app ./
USER $APP_UID
# HTTPS only (ADR-0013): REST, /health and gRPC on the same port. The base image's
# plaintext port (ASPNETCORE_HTTP_PORTS=8080) is cleared; Kestrel endpoints and the
# certificate come from configuration (see deploy/docker-compose.yml).
ENV ASPNETCORE_HTTP_PORTS=
EXPOSE 7080
ENTRYPOINT ["dotnet", "Forge.Api.dll"]

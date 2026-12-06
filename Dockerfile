# PRUDENCE — single deployable image: ASP.NET Core API serving the built React app.
# Build:  docker build -t prudence .
# Run:    see docker-compose.yml (profile "app") or docs/DEPLOYMENT.md

# ---- 1. Web (React + Vite) ----
FROM node:24-alpine AS web
WORKDIR /src/web
COPY web/package.json web/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
# vite.config.ts writes the bundle into the API's wwwroot
RUN mkdir -p /src/backend/src/Prudence.Api && npm run build

# ---- 2. API (.NET 10) ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS api
WORKDIR /src/backend
COPY backend/Prudence.slnx backend/dotnet-tools.json ./
COPY backend/src/Prudence.Domain/Prudence.Domain.csproj src/Prudence.Domain/
COPY backend/src/Prudence.Infrastructure/Prudence.Infrastructure.csproj src/Prudence.Infrastructure/
COPY backend/src/Prudence.Connectors/Prudence.Connectors.csproj src/Prudence.Connectors/
COPY backend/src/Prudence.Api/Prudence.Api.csproj src/Prudence.Api/
RUN dotnet restore src/Prudence.Api/Prudence.Api.csproj
COPY backend/src/ src/
COPY --from=web /src/backend/src/Prudence.Api/wwwroot src/Prudence.Api/wwwroot
RUN dotnet publish src/Prudence.Api/Prudence.Api.csproj -c Release -o /app --no-restore /p:UseAppHost=false

# ---- 3. Runtime ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=0
COPY --from=api /app ./
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Prudence.Api.dll"]

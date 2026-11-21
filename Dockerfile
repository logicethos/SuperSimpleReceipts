# SSReceipts — Cursor Apps / container deploy (no local printer).
FROM node:22-bookworm AS frontend
WORKDIR /src/frontend
COPY frontend/package.json frontend/package-lock.json ./
RUN npm ci
COPY frontend/ ./
RUN npm run build

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY libs/KashFlow ./libs/KashFlow
COPY SuperSimpleReceipts.Api ./SuperSimpleReceipts.Api
COPY data ./data
RUN dotnet restore SuperSimpleReceipts.Api/SuperSimpleReceipts.Api.csproj \
 && dotnet publish SuperSimpleReceipts.Api/SuperSimpleReceipts.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
WORKDIR /app
ENV ASPNETCORE_URLS=http://0.0.0.0:8080
ENV PORT=8080
ENV ENABLE_PRINT_SPOOL=false
COPY --from=build /app/publish .
COPY --from=frontend /src/frontend/dist ./wwwroot
COPY data/seed-from-local.json ./data/seed-from-local.json
EXPOSE 8080
# Hosting platforms inject PORT; fall back to 8080 for local docker runs.
ENTRYPOINT ["/bin/sh", "-c", "export ASPNETCORE_URLS=http://0.0.0.0:${PORT:-8080}; exec dotnet SuperSimpleReceipts.Api.dll"]

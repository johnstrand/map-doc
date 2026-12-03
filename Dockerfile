FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG TARGETARCH
WORKDIR /src

# Copy solution and project files first for dependency layer caching
COPY Directory.Build.props global.json MapDoc.sln ./
COPY src/MapDoc.Core/MapDoc.Core.csproj src/MapDoc.Core/
COPY src/MapDoc.Data/MapDoc.Data.csproj src/MapDoc.Data/
COPY src/MapDoc.Migrations.MySql/MapDoc.Migrations.MySql.csproj src/MapDoc.Migrations.MySql/
COPY src/MapDoc.Migrations.PostgreSql/MapDoc.Migrations.PostgreSql.csproj src/MapDoc.Migrations.PostgreSql/
COPY src/MapDoc.Migrations.Sqlite/MapDoc.Migrations.Sqlite.csproj src/MapDoc.Migrations.Sqlite/
COPY src/MapDoc.Migrations.SqlServer/MapDoc.Migrations.SqlServer.csproj src/MapDoc.Migrations.SqlServer/
COPY src/MapDoc.Web/MapDoc.Web.csproj src/MapDoc.Web/

RUN set -eu; \
    case "${TARGETARCH:-}" in \
        amd64) ARCH_ARGS="-a x64" ;; \
        arm64) ARCH_ARGS="-a arm64" ;; \
        *) ARCH_ARGS="" ;; \
    esac; \
    dotnet restore src/MapDoc.Web/MapDoc.Web.csproj ${ARCH_ARGS}

# Copy application source and publish
COPY src/ src/
RUN set -eu; \
    case "${TARGETARCH:-}" in \
        amd64) ARCH_ARGS="-a x64" ;; \
        arm64) ARCH_ARGS="-a arm64" ;; \
        *) ARCH_ARGS="" ;; \
    esac; \
    dotnet publish src/MapDoc.Web/MapDoc.Web.csproj \
        -c Release \
        ${ARCH_ARGS} \
        --no-self-contained \
        -o /app/publish \
        /p:UseAppHost=false; \
    test -f /app/publish/wwwroot/_framework/blazor.web.js

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
LABEL org.opencontainers.image.title="json-map-documenter" \
      org.opencontainers.image.description="BizTalk-style Data Transformation Documentation Studio" \
      org.opencontainers.image.source="https://github.com/johnstrand/map-doc"

WORKDIR /app

# Prepare persistent SQLite data directory owned by non-root app user (when Database__Provider=Sqlite)
RUN mkdir -p /data && chown -R "$APP_UID:$APP_UID" /data

COPY --from=build --chown=$APP_UID:$APP_UID /app/publish .

ENV ASPNETCORE_HTTP_PORTS=8080 \
    Database__Provider=SqlServer \
    ConnectionStrings__Sqlite="Data Source=/data/mapdoc.db" \
    Database__AutoMigrate=true \
    Database__SeedDemoData=false \
    Auth__Provider=None \
    HttpsRedirection__Enabled=false

EXPOSE 8080
VOLUME ["/data"]

USER $APP_UID
ENTRYPOINT ["dotnet", "MapDoc.Web.dll"]

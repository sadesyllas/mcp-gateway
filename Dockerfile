FROM mcr.microsoft.com/dotnet/sdk:11.0.101-alpine3.25 AS source
WORKDIR /build
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
FROM source AS build
RUN dotnet publish src/Hosts/MCPKoskino.Portal.Host -c Release -o /publish --no-self-contained

FROM source AS controlled-build
COPY tests/https/ControlledMetadata.cs src/Hosts/MCPKoskino.Portal.Host/
RUN dotnet publish src/Hosts/MCPKoskino.Portal.Host -c Release -o /publish --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-alpine3.25 AS runtime
WORKDIR /app
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "MCPKoskino.Portal.Host.dll"]

# This explicit test target is never a parent of the default portal image.
FROM runtime AS controlled
COPY --from=controlled-build /publish/ ./

FROM runtime AS portal
COPY --from=build /publish/ ./

FROM mcr.microsoft.com/dotnet/sdk:11.0.101-alpine3.25 AS build
WORKDIR /build
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/ src/
RUN dotnet publish src/Hosts/MCPKoskino.Portal.Host -c Release -o /publish --no-self-contained

FROM mcr.microsoft.com/dotnet/aspnet:11.0.1-alpine3.25
WORKDIR /app
COPY --from=build /publish/ ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "MCPKoskino.Portal.Host.dll"]

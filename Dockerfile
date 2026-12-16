FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/MeridianERP.Core/MeridianERP.Core.csproj src/MeridianERP.Core/
COPY src/MeridianERP.Infrastructure/MeridianERP.Infrastructure.csproj src/MeridianERP.Infrastructure/
COPY src/MeridianERP.Api/MeridianERP.Api.csproj src/MeridianERP.Api/
RUN dotnet restore src/MeridianERP.Api/MeridianERP.Api.csproj

COPY src/ src/
RUN dotnet publish src/MeridianERP.Api/MeridianERP.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "MeridianERP.Api.dll"]

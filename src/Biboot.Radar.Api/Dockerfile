FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Biboot.Radar.slnx ./
COPY src/Biboot.Radar.Domain ./src/Biboot.Radar.Domain
COPY src/Biboot.Radar.Infrastructure ./src/Biboot.Radar.Infrastructure
COPY src/Biboot.Radar.Api ./src/Biboot.Radar.Api
RUN dotnet restore src/Biboot.Radar.Api/Biboot.Radar.Api.csproj
RUN dotnet publish src/Biboot.Radar.Api/Biboot.Radar.Api.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Biboot.Radar.Api.dll"]

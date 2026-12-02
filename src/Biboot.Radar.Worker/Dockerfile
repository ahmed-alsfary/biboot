FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Biboot.Radar.slnx ./
COPY src/Biboot.Radar.Domain ./src/Biboot.Radar.Domain
COPY src/Biboot.Radar.Infrastructure ./src/Biboot.Radar.Infrastructure
COPY src/Biboot.Radar.Worker ./src/Biboot.Radar.Worker
RUN dotnet restore src/Biboot.Radar.Worker/Biboot.Radar.Worker.csproj
RUN dotnet publish src/Biboot.Radar.Worker/Biboot.Radar.Worker.csproj -c Release -o /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "Biboot.Radar.Worker.dll"]

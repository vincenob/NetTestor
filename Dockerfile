# TakeSplitter hosted mode: web app + worker in one container, ffmpeg included.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY Directory.Build.props TakeSplitter.sln ./
COPY src/ src/
RUN dotnet publish src/TakeSplitter.Web/TakeSplitter.Web.csproj -c Release -o /app /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
RUN apt-get update && apt-get install -y --no-install-recommends ffmpeg && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    TakeSplitter__DataDir=/data \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1
VOLUME ["/data"]
EXPOSE 8080
ENTRYPOINT ["dotnet", "TakeSplitter.Web.dll"]

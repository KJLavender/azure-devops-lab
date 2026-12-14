# 用 repo 根目錄當 build context：
#   docker build -f src/Incidents.Notifier/Dockerfile -t incident-notifier .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /repo
COPY Directory.Build.props ./
COPY src/ src/
RUN dotnet publish src/Incidents.Notifier/Incidents.Notifier.csproj -c Release -o /app

# chiseled：沒有 shell、沒有套件管理器，只留執行 .NET 需要的檔案，被掃出的漏洞少很多。
# -extra 版多了 ICU 和時區資料，中文和時間顯示才正常。
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra AS runtime
ARG APP_VERSION=dev
ENV APP_VERSION=$APP_VERSION \
    ASPNETCORE_HTTP_PORTS=8080
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Incidents.Notifier.dll"]

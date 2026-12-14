# 用 repo 根目錄當 build context：
#   docker build -f src/Incidents.Api/Dockerfile -t incident-api .

# 第一階段：用 SDK image 編譯（裡面有編譯器，很大，不會進到最後的 image）
FROM mcr.microsoft.com/dotnet/sdk:11.0 AS build
WORKDIR /repo
COPY Directory.Build.props ./
COPY src/ src/
RUN dotnet publish src/Incidents.Api/Incidents.Api.csproj -c Release -o /app

# 第二階段：只放執行需要的 runtime，image 比較小、可攻擊的東西比較少
# chiseled：沒有 shell、沒有套件管理器，只留執行 .NET 需要的檔案，被掃出的漏洞少很多。
# -extra 版多了 ICU 和時區資料，中文和時間顯示才正常。
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra AS runtime
ARG APP_VERSION=dev
ENV APP_VERSION=$APP_VERSION \
    ASPNETCORE_HTTP_PORTS=8080
WORKDIR /app
COPY --from=build /app .
# 官方 image 內建的非 root 使用者（UID 1654）
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "Incidents.Api.dll"]

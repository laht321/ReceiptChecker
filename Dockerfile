FROM mcr.microsoft.com/dotnet/sdk:8.0-bookworm-slim AS build
WORKDIR /src
COPY ReceiptChecker/ReceiptChecker.csproj ReceiptChecker/
RUN dotnet restore ReceiptChecker/ReceiptChecker.csproj
COPY ReceiptChecker/ ReceiptChecker/
RUN dotnet publish ReceiptChecker/ReceiptChecker.csproj -c Release --no-restore -o /app/publish -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0-bookworm-slim
WORKDIR /app
COPY --from=build /app/publish .
ENV ASPNETCORE_HTTP_PORTS=8099 \
	ASPNETCORE_ENVIRONMENT=Production \
	ReceiptDatabasePath=/data/receipts.db \
	DataProtectionPath=/data/keys \
	HttpsRedirectionEnabled=false
RUN mkdir -p /data/keys
EXPOSE 8099
ENTRYPOINT ["dotnet", "ReceiptChecker.dll"]

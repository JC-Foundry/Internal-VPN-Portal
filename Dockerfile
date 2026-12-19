FROM mcr.microsoft.com/dotnet/aspnet:11.0

WORKDIR /app

COPY publish/ ./

ENV ASPNETCORE_ENVIRONMENT=Production \
    ASPNETCORE_HTTP_PORTS="" \
    ASPNETCORE_HTTPS_PORTS=8443 \
    TZ=Europe/London

USER $APP_UID

EXPOSE 8443

ENTRYPOINT ["dotnet", "VPN-Portal.dll"]
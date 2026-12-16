@echo off
setlocal
dotnet run --project "%~dp0src\MeridianERP.Desktop\MeridianERP.Desktop.csproj" -c Release
endlocal

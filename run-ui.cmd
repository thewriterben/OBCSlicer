@echo off
rem OBCSlicer GUI — builds if needed, then serves http://127.0.0.1:8771/
cd /d "%~dp0"
dotnet build src\obcslicer-ui\obcslicer-ui.csproj -c Release --nologo -v q || exit /b 1
dotnet build src\fieldengine\fieldengine.csproj -c Release --nologo -v q
rem The server opens the page itself: the address carries this run's token.
dotnet run --project src\obcslicer-ui -c Release --no-build

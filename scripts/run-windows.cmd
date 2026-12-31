@echo off
setlocal
pushd "%~dp0..\app" || exit /b 1
if not defined MONOFLOW_DOTNET set "MONOFLOW_DOTNET=dotnet"
"%MONOFLOW_DOTNET%" MonoFlow.Web.dll %*
set "MONOFLOW_EXIT_CODE=%ERRORLEVEL%"
popd
exit /b %MONOFLOW_EXIT_CODE%

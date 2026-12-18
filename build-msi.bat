@echo off
setlocal EnableExtensions
rem ---------------------------------------------------------------------------
rem  Builds BackMaster.msi (through build.ps1) and uploads it to GitHub.
rem    build-msi.bat              tests + build + offer to upload
rem    build-msi.bat -SkipTests   build without running the tests
rem  Needs: the .NET 8 SDK (or later) and Git. WiX comes from NuGet by itself.
rem  Upload: an MSI under GitHub's 100 MB file limit is committed to the repo
rem  (artifacts\BackMaster.msi, as before). A larger one is attached to a
rem  GitHub Release instead, which needs the GitHub CLI (gh) to be signed in.
rem ---------------------------------------------------------------------------
cd /d "%~dp0"

where dotnet >nul 2>&1
if errorlevel 1 (
    echo The .NET SDK was not found. Install the .NET 8 SDK from
    echo https://dotnet.microsoft.com/download and run this file again.
    goto :fail
)

echo ==^> Building BackMaster
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" %*
if errorlevel 1 (
    echo.
    echo The build failed; nothing was uploaded.
    goto :fail
)

set "MSI=artifacts\BackMaster.msi"
if not exist "%MSI%" (
    echo %MSI% was not created; nothing was uploaded.
    goto :fail
)
for %%F in ("%MSI%") do set "SIZE=%%~zF"
for /f "usebackq delims=" %%V in (`powershell -NoProfile -Command "(Get-Content build.ps1 | Select-String 'Version = .(\d+\.\d+\.\d+).').Matches[0].Groups[1].Value"`) do set "VERSION=%%V"
echo.
echo Built %MSI% - version %VERSION%, %SIZE% bytes.
echo.

where git >nul 2>&1
if errorlevel 1 (
    echo Git was not found, so the MSI was not uploaded. It is ready at %MSI%.
    goto :done
)

choice /c YN /m "Upload this MSI to GitHub now"
if errorlevel 2 (
    echo Not uploaded. The MSI is ready at %MSI%.
    goto :done
)

rem GitHub refuses files of 100 MB (104857600 bytes) or more in a repository.
if %SIZE% GEQ 104857600 goto :release

echo ==^> Committing and pushing the MSI
git add -f "%MSI%" artifacts\publish\BackMaster.Service.exe artifacts\publish\BackMaster.Tray.exe
git commit -m "Build BackMaster %VERSION% MSI"
if errorlevel 1 (
    echo Nothing new to commit, or the commit failed.
    goto :fail
)
git push
if errorlevel 1 (
    echo The push failed. Check your internet connection and GitHub sign-in, then run: git push
    goto :fail
)
echo.
echo Uploaded. Download it from the repository: artifacts\BackMaster.msi
goto :done

:release
echo The MSI is 100 MB or larger, too big to commit; attaching it to a GitHub Release instead.
where gh >nul 2>&1
if errorlevel 1 (
    echo The GitHub CLI ^(gh^) was not found. Upload it by hand: on GitHub open
    echo Releases ^> Draft a new release, tag v%VERSION%, and attach %MSI%.
    goto :done
)
gh release create "v%VERSION%" "%MSI%" --title "BackMaster %VERSION%" --notes "BackMaster %VERSION% installer. Install it over the previous version; the upgrade does not ask for the phrase."
if errorlevel 1 (
    echo Creating the release failed. If v%VERSION% already exists, replace the file with:
    echo   gh release upload v%VERSION% "%MSI%" --clobber
    goto :fail
)
echo.
echo Uploaded to the GitHub release v%VERSION%.
goto :done

:fail
echo.
pause
exit /b 1

:done
echo.
pause
exit /b 0

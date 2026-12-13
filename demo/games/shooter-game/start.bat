@echo off
chcp 65001 >nul
rem 代号：靶场 — 本地静态服务器启动脚本
cd /d "%~dp0"
where python >nul 2>nul
if errorlevel 1 (
  echo [错误] 未找到 Python。请安装 Python 3，或改用任意静态服务器托管本目录。
  pause
  exit /b 1
)
start "shooter-server" /min python -m http.server 8765
timeout /t 1 /nobreak >nul
start "" http://localhost:8765/index.html
echo.
echo 游戏已启动：http://localhost:8765/index.html
echo 服务器在最小化窗口 "shooter-server" 中运行，关闭该窗口即可停止。
timeout /t 5 >nul
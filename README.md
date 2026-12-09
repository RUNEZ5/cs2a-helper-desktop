# CS2A Helper Desktop

Нативное Windows-приложение CS2A Helper. Разрабатывается параллельно с Android-версией в отдельном репозитории.

## Технологии
- C# / .NET 8 / WPF
- Windows x64, self-contained single-file EXE
- Локальные настройки и журналы в \`%LOCALAPPDATA%/CS2A Helper\`
- JWT защищается Windows DPAPI для текущего пользователя

## Сборка
Требуется .NET 8 SDK и Windows:
\`\`\`powershell
dotnet restore src/CS2A.Helper.Desktop/CS2A.Helper.Desktop.csproj
dotnet publish src/CS2A.Helper.Desktop/CS2A.Helper.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
\`\`\`

## Статус разработки
Начальный интерфейс, звёздный фон, навигация, локальные настройки, журнал, каталог розыгрышей, парсер и ручная активация промокодов уже находятся в проекте. Аккаунт пока подключается вручную через JWT, сохранённый DPAPI. Ферма, автоучастие, Telegram-мониторинг и чат ещё переносятся и не запускаются в этой версии.

## Автоматическая сборка
GitHub Actions собирает self-contained EXE для Windows x64 при push в main, pull request и запуске вручную. Релиз публикуется при push тега \`v*\`.

## Безопасность
Не добавляйте токены, пароли или файлы пользовательских сессий в репозиторий. Приложение не передаёт JWT разработчику.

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
В проекте есть звёздный интерфейс, навигация, локальные настройки и журнал; ручная активация промокодов, ручное получение/открытие ежедневного яйца (с опциональной продажей предмета) и ручное участие в розыгрыше подключены к API. Аккаунт пока подключается вручную через JWT, сохранённый с помощью DPAPI. Автоматические расписания фермы и розыгрышей, Telegram-мониторинг и фоновая отправка в чат ещё переносятся и в этой версии не запускаются.

## Автоматическая сборка
GitHub Actions собирает self-contained EXE для Windows x64 при push в main, pull request и запуске вручную. Релиз публикуется при push тега \`v*\`.

## Безопасность
Не добавляйте токены, пароли или файлы пользовательских сессий в репозиторий. Приложение не передаёт JWT разработчику.

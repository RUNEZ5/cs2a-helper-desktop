# CS2A Helper Desktop

Нативное Windows-приложение CS2A Helper. Проект развивается параллельно с Android-версией в отдельном репозитории.

## Стек
- C# / .NET 8
- WPF
- Windows x64, self-contained single-file EXE
- Локальные настройки и журналы в `%LOCALAPPDATA%/CS2A Helper`

## Сборка локально
Требуется .NET 8 SDK и Windows:
```powershell
dotnet restore src/CS2A.Helper.Desktop/CS2A.Helper.Desktop.csproj
dotnet publish src/CS2A.Helper.Desktop/CS2A.Helper.Desktop.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```

## Статус
Это начальная версия настольной оболочки. Звёздный фон, навигация, настройки и журнал событий уже входят в основу. Перенос сетевых функций, авторизации, фермы, розыгрышей, Telegram-мониторинга и чата выполняется поэтапно. Интерфейс не должен имитировать успешную работу модулей, пока они не подключены.

## Автоматическая сборка
GitHub Actions собирает self-contained EXE для Windows x64 на push в `main`, pull request и запуск вручную. Релиз публикуется при push тега `v*`.

## Безопасность
JWT и учётные данные не включаются в репозиторий. Не добавляйте секреты, токены или файлы пользовательских сессий в коммиты.

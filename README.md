# sash1k uninstaller

Утилита для Windows, которая удаляет программы и приложения Microsoft Store и помогает очистить то, что осталось после удаления.

## Скачать

**[Скачать для Windows x64 (.exe)](https://github.com/sash1k001/sash1k-uninstaller/releases/latest/download/sash1k-uninstaller.exe)**

Скачайте и запустите `sash1k-uninstaller.exe`. Среда .NET уже включена в файл. [Описание последнего выпуска](https://github.com/sash1k001/sash1k-uninstaller/releases/latest).

![Список установленных программ в sash1k uninstaller](docs/images/sash1k-uninstaller.png)

## Возможности

- Отдельные списки обычных программ и приложений Windows с поиском по названию.
- Очистка связанных файлов, папок и ключей реестра после штатного удаления программы.
- Ручной выбор остатков и режим автоматической очистки.
- Русский интерфейс со светлой и тёмной темами. Выбранная тема и режим очистки сохраняются между запусками.

## Как пользоваться

1. Выберите приложение в разделе **«Программы»** или **«Приложения Windows»**.
2. Нажмите **«Удалить с очисткой»** и подтвердите удаление. Если нужны права администратора, запрос покажет Windows.
3. После удаления просмотрите найденные остатки. Можно отметить отдельные элементы, выбрать все или пропустить очистку.

Ручной выбор включён по умолчанию. Если поставить галочку **«Абсолютная чистка»** в настройках, утилита удалит все найденные и повторно проверенные остатки автоматически после штатного удаления.

Для обычных программ утилита проверяет каталог установки, известные расположения данных и подходящие ключи реестра. Приложения Microsoft Store удаляются средствами Windows для текущего пользователя, после чего утилита проверяет каталог данных пакета. Windows может запрещать удаление системных приложений.

## Сборка и запуск

Проект написан на C# и WPF. Для сборки нужен [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). Утилита проверена на Windows 11 x64.

```powershell
git clone https://github.com/sash1k001/sash1k-uninstaller.git
cd sash1k-uninstaller
dotnet run --project .\src\Sash1k.Uninstaller\Sash1k.Uninstaller.csproj -c Release
```

Чтобы собрать автономный EXE для Windows x64, запустите команду из корня репозитория.

```powershell
dotnet publish .\src\Sash1k.Uninstaller\Sash1k.Uninstaller.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o .\publish
```

Готовый файл `publish\sash1k-uninstaller.exe` можно запустить без отдельной установки .NET.

## Обратная связь

Если нашли ошибку, укажите версию Windows, имя приложения и шаги, на которых она возникает. [Сообщить об ошибке или предложить улучшение](https://github.com/sash1k001/sash1k-uninstaller/issues).

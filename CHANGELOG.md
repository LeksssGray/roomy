# Changelog

## 0.6.0

- Roomy для Windows проверяет новые версии через GitHub Releases. Сборки 0.6.0 без Authenticode-подписи открывают страницу релиза для ручного обновления.
- В Windows подготовлена установка подписанных обновлений на месте с восстановлением предыдущего EXE при сбое запуска. Этот режим рассчитан на будущие подписанные сборки.

## 0.5.0

- Из [Roomy 0.1.3–0.1.9](https://github.com/krezio/roomy/compare/388fac0d...38385fce) перенесены обновления Windows. Очистка пропускает junction, символические ссылки и каталоги распаковки .NET. Загрузки и выбранные остатки можно отправлять в корзину.
- Добавлены кэши Spotify, Teams и игровых лаунчеров, ручная проверка возможных остатков в AppData, просмотр файла гибернации и управление гибернацией через Windows.
- Карта диска открывает папки в Проводнике, копирует пути, сохраняет отчёты и подписывает виртуальные диски Docker, WSL и Hyper-V. Эти операции доступны и для папки, открытой из карточки программы.
- Добавлены статистика очистки, проверка обновлений нашего репозитория, журнал ошибок, разворачивание списков и улучшения доступности. Обновлены локализация, отображение размеров и учёт игр Steam.

## 0.1.2

- **Settings window.** Choose whether Roomy starts with Windows and how it checks in the background.
- **Low disk space alerts.** Optional background check that lets you know when a drive is running low.
- **Weekly cache check.** Optional reminder when at least 1 GB of temp files and app caches could be cleared. Nothing is deleted without you reviewing it.
- Only one copy of Roomy runs at a time; opening it again brings the existing window forward.
- The Settings window now shows the Roomy version.
- Clearer wording throughout the app.

## 0.1.1

- New graphite look for the app.
- Updated screenshots and demo.

## 0.1.0

- First release: scan, plain-English results, space map, biggest files and share card.

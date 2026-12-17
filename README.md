# Cities: Skylines AI Builder (`AIBuilder`)

Внутриигровой мод для **Cities: Skylines (Steam)**, который добавляет нативное окно чата с локальным ИИ-архитектором (на базе **Ollama**), инструмент выделения области на карте, процедурную генерацию уникальных районов и модуль самовосстановления инфраструктуры (**Надзор**).

## Возможности

- **Нативный UI внутри игры (`ChatWindowUI`):** окно «AI Архитектор» в стиле Cities: Skylines, кнопка переключения и горячая клавиша `Ctrl+Shift+A`.
- **Выделение области на карте (`AreaSelectTool`):** интерактивный прямоугольный селектор рельефа с анализом высот, водных преград, дорог, зданий и открытых концов шоссе/улиц (`MapExporter`, `CityDiagnostics`).
- **Локальный ИИ-архитектор (`OllamaClient` + `cities-architect`):** работает локально через Ollama (`http://127.0.0.1:11434/api/chat`, модель на базе `qwen2.5:1.5b`) с автоматическим запуском `ollama serve` и встроенным fallback-парсером команд.
- **Процедурная генерация районов (`LocalArchitect`):**
  - уникальная геометрия при каждом запросе (`subdivision`, `multi_hub_web`, `organic_spine`, `terraces`);
  - поддержка размеров `small`, `medium` и `large` (`100+` зданий);
  - двухфазное строительство (сначала дорожная сеть, затем сервисы с проверкой `BuildingTool.CheckSpace`, зоны, водопровод, электричество и границы района).
- **Надзор за инфраструктурой (`InfrastructureWatchdog`):**
  - проверяет здания на подключение к дорогам, воде, канализации и электричеству;
  - автоматически прокладывает недостающие трубы, ЛЭП/генерацию, разворачивает и переставляет проблемные сервисные здания к ближайшей свободной улице.
- **HTTP-мост (`BridgeServer`) и CLI (`tools/BridgeCli.cs`):** локальный API `127.0.0.1:8765` для внешней автоматизации, экспорта области и тестовых сборок.

## Структура проекта

- `src/` — исходники C# мода (`.NET 3.5 / C# 5` под компилятор Cities: Skylines):
  - `Mod.cs` — точка входа `IUserMod` / `LoadingExtensionBase`
  - `ChatWindowUI.cs` — интерфейс чата и кнопки управления
  - `AreaSelectTool.cs` — выделение прямоугольника области и оверлей
  - `MapExporter.cs` — экспорт рельефа, воды, дорог и зданий выбранной зоны
  - `CityDiagnostics.cs` — диагностика спроса R/C/I и проблемных зданий
  - `DistrictBuilder.cs` — выполнение планов (`NetTool.CreateNode`, `BuildingManager.CreateBuilding`, `ZoneBlock`, `TryFindClearRoadsideSpot`, `Undo`)
  - `LocalArchitect.cs` — процедурные планировки, мосты/соединение дорог и ремонт инфраструктуры
  - `InfrastructureWatchdog.cs` — фоновый и пост-строительный надзор
  - `OllamaClient.cs` — интеграция с Ollama и гарантия выполнения команд
  - `BridgeServer.cs` — локальный HTTP-сервер управления
  - `SimpleJson.cs` — встроенный парсер/сериализатор JSON без внешних зависимостей
- `tools/BridgeCli.cs` — консольная утилита для работы с `BridgeServer`
- `Modelfile` — конфигурация кастомной модели `cities-architect` для Ollama
- `build.cmd` — сборка `AIBuilder.dll` через `csc.exe` и установка в папку модов игры

## Установка и сборка

### 1. Локальная модель Ollama
1. Установите [Ollama](https://ollama.com/).
2. Скачайте базовую модель и создайте `cities-architect`:
   ```cmd
   ollama pull qwen2.5:1.5b
   ollama create cities-architect -f Modelfile
   ```

### 2. Сборка и установка мода (Windows / Steam)
Запустите из корня репозитория:
```cmd
build.cmd
```
Скрипт скомпилирует `src\*.cs` против сборок в `Cities_Skylines\Cities_Data\Managed` и автоматически поместит `AIBuilder.dll` в `%LOCALAPPDATA%\Colossal Order\Cities_Skylines\Addons\Mods\AIBuilder\AIBuilder.dll`.

Запустите **Cities: Skylines**, включите **AI Builder** в диспетчере контента («Моды») и загрузите карту.

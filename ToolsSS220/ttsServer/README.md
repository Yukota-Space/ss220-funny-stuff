## Локальный TTS SS220

Сервис озвучивает реплики и предпрослушивание голосами модели Silero. Для запуска нужны Python 3.11+ и пакеты из `requirements.txt`.

1. Запустите `install_requirements.bat` или выполните `python -m pip install -r requirements.txt` в папке `ToolsSS220/ttsServer`.
2. Запустите `launch_server.bat` или выполните `python tts_server.py`. При первом запуске сервис загрузит модель `v3_1_ru`, если рядом ещё нет `model.pt`.
3. Укажите адрес сервиса в конфигурации игрового сервера.

```toml
[tts]
enabled = true
timeout = 15.0

[tts.silero]
enabled = true
api_url = "http://127.0.0.1:5005/tts/"
```

`GET /tts/voices` возвращает список дикторов из загруженной модели. Игра получает этот список автоматически. Чтобы загрузить другую совместимую модель Silero, укажите её файл как `model.pt` и перезапустите сервис. Если модель готовится или запускается позже игрового сервера, каталог обновится после её запуска.

Исходный сервис — [Vladisvell](https://github.com/Vladisvell) и [Paradise SS220](https://github.com/ss220-space/Paradise). Модели предоставлены [Silero](https://github.com/snakers4/silero-models).

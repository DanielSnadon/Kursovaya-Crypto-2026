# Coursework on Fundamentals of Cryptography
#  Variant 5 ≡ RC5 + Camellia
## Student: Федосов Д.А. М8О-312БВ-24
- - -

#### Запуск

Из корня репозитория:

```bash
docker compose up -d --wait
dotnet run --project CryptoChat.Server --no-launch-profile
```

В двух других терминалах:

```bash
Chat__Profile=alice Chat__ListenUrl=http://127.0.0.1:6770 dotnet run --project CryptoChat.Client --no-launch-profile
```

```bash
Chat__Profile=bob Chat__ListenUrl=http://127.0.0.1:6771 dotnet run --project CryptoChat.Client --no-launch-profile
```

<br>
<br>
<br>

### Работа работается...
![cat](media/workenCat.gif)

#### [Список файлов курсовой работы и их предназначение](fileInfo.md)

- - -
## Current total number of visits of all repositories related to 5 semester.
<img src="https://count.getloli.com/@snadon5sem?name=snadon5sem&theme=e621&padding=7&offset=0&align=top&scale=1&pixelated=1&darkmode=auto" alt="Счётчик посещений репозиториев 5 семестра должен быть тут, но у тебя, вероятно, ещё не прогрузился..." />

2026 - [DanielSnadon](https://github.com/DanielSnadon)
```
  ____
 /    \______
|            |         < Файлы и их предназначения >
|            |              
|____________|
```

##  Алгоритмы

### RC5

- RC5/ops32.cs -- операции для 32-битных слов
- RC5/KeyExpansion.cs -- получение раундовых ключей для RC5
- RC5/RC5.cs -- основной файл алгоритма RC5

### Camellia

- Camelia/Camelia.cs -- основной файл алгоритма Camellia

### Файлы, взятые из первой лабораторной работы

- Lab1ImportedStaff/CipherContext.cs -- паддинги и шифрование файлов с режимами (и обратные им)
- Lab1ImportedStaff/CryptoModes.cs -- файл с именами паддингов и режимов шифрования
- Lab1ImportedStaff/Interfaces.cs -- интерфейсы, реализуемые алгоритмами шифрования (чтобы под CipherContext.cs подходило)

### Файлы, взятые из четвёртой лабораторной работы

- Lab4ImportedStaff/DiffieHellman.cs -- реализация протокола Диффи-Хеллмана
- Lab4ImportedStaff/HelperFuncs.cs -- вспомогательные функции

## Сервер

- CryptoChat.Server/Program.cs -- запуск HTTP API, аутентификация, контакты, комнаты и доставка пакетов
- CryptoChat.Server/ChatState.cs -- аккаунты, контактные запросы и состояние комнат
- CryptoChat.Server/ChatBroker.cs -- публикация, получение и подтверждение доставки фрагментов RabbitMQ

## Веб-приложение

- CryptoChat.Client/Program.cs -- локальный HTTP API и запуск веб-интерфейса
- CryptoChat.Client/ChatClient.cs -- сеанс пользователя, комнаты, фрагментация, прогресс и отмена
- CryptoChat.Client/ChatRelay.cs -- HTTP-запросы от локального клиента к серверу
- CryptoChat.Client/MessageCrypto.cs -- ключи фрагментов, шифрование, HMAC и дешифрование
- CryptoChat.Client/ClientStore.cs -- история и закрытые числа Диффи–Хеллмана в SQLite
- CryptoChat.Client/wwwroot/ -- страница, стили и браузерные действия
- compose.yaml -- локальный запуск RabbitMQ

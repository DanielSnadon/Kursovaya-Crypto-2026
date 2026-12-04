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

## Веб-приложение
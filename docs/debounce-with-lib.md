# Debounce distribuído com `DistributedDebounceThrottle`

Este documento descreve a implementação alternativa do debounce no chatbot usando a biblioteca [`DistributedDebounceThrottle`](https://github.com/coddicat/DistributedDebounceThrottle) no lugar do mecanismo custom baseado em `RPUSH/LRANGE/SET NX EX`.

Comparar com [`debounce.md`](./debounce.md) — este documento assume familiaridade com o problema e foca em como a lib muda a arquitetura.

---

## 1. O que a lib entrega e o que ela **não** entrega

**Entrega (para o Cenário A):**
- Agrupamento em rajada: se várias chamadas `DispatchAsync` chegam dentro do intervalo, só a última executa a `Func<Task>` fornecida.
- Coordenação distribuída via RedLock (algoritmo RedLock com uma única instância Redis).
- Duas chaves por dispatcher: `:init` (primeira chamada da janela) e `:time` (último timestamp), gerenciadas internamente.
- API pública mínima: `IDebounceThrottle.DebounceDispatcher(id, interval, maxDelay?).DispatchAsync(fn)`.

**Não entrega (para o Cenário B):**
- Não sabe nada sobre "mensagem pendente" ou "história". A `Func<Task>` que você passa é opaca para a lib.
- Não tem post-check nativo. Se uma mensagem chega enquanto a IA processa, a lib **não** cancela a resposta.
- Pior: enquanto sua `Func<Task>` executa, o `LockKey` fica preso; novas chamadas `DispatchAsync` retornam silenciosamente (`return`). Isso significa que **a mensagem do Cenário B seria perdida do agendador** se você só usasse a lib.

**Consequência:** o Cenário B precisa ser resolvido pelo seu código, usando o Mongo como fonte da verdade do "o que ainda não foi processado".

---

## 2. Visão geral da nova arquitetura

```
┌─────────┐   POST /messages    ┌──────────────────┐
│ Cliente │────────────────────▶│ ProcessMessage   │
└─────────┘                     │  .ReceiveAsync   │
                                │                  │
                                │ 1. Salva no Mongo│
                                │    Processed=false│
                                │ 2. Schedule      │
                                │    (fire & forget)│
                                │ 3. Retorna 202   │
                                └────────┬─────────┘
                                         │
                                         ▼
                                ┌──────────────────┐
                                │ DebouncedBatch   │
                                │   Scheduler      │
                                │                  │
                                │ DebounceDispatcher│
                                │  .DispatchAsync  │
                                │  (lib faz o wait)│
                                └────────┬─────────┘
                                         │
                                         ▼
                                ┌──────────────────┐
                                │ ProcessMessage   │
                                │ .ProcessBatch    │
                                │  (scope novo)    │
                                │                  │
                                │ 1. GetUnprocessed│
                                │ 2. cutoff = last │
                                │ 3. GetUpTo(cutoff)│
                                │ 4. Chama IA      │
                                │ 5. HasNewer?     │
                                │ 6a. Mark + Save +│
                                │     Dispatch     │
                                │  ou              │
                                │ 6b. Reschedule   │
                                └──────────────────┘
```

**Grande mudança**: o Redis não guarda mais mensagens/tokens/snapshots. Só as chaves internas da lib. O Mongo passa a ser a única fonte da verdade sobre "quais mensagens ainda não foram processadas" (flag `Processed`).

---

## 3. Tecnologias

| Componente | Pacote/Ferramenta | Papel |
|---|---|---|
| Debounce distribuído | `DistributedDebounceThrottle 1.0.0` (NuGet) | Agenda `Func<Task>` com debounce, coordenado via Redis |
| Lock distribuído | `RedLock.net 2.3.2` (dep transitiva) | RedLock com single-instance Redis |
| Cliente Redis | `StackExchange.Redis 2.8.16` | Compartilhado com o resto do app |
| Persistência | `MongoDB.Driver 3.3.0` | Fonte da verdade das mensagens |

---

## 4. Modelo de dados

### 4.1 No Mongo (collection `messages`)

Campo novo: `Processed: bool`.

| Campo | Tipo | Propósito |
|---|---|---|
| `_id` (MessageId) | Guid | PK |
| `ConversationId` | string | agrupador |
| `Role` | string | "user" ou "assistant" |
| `Contents.Text` | string | conteúdo |
| `CreatedAt` | DateTime UTC | ordem cronológica + cutoff |
| `Processed` | bool | **novo**: `false` até entrar num batch bem-sucedido |

Regra: só mensagens `Role=user` são candidatas a "unprocessed". Assistant messages são criadas já `Processed=true` (apenas para preservar histórico).

### 4.2 No Redis (gerenciado pela lib)

Para cada `dispatcherId` (usamos `ConversationId`):

| Chave | Tipo | TTL | Gerenciada por |
|---|---|---|---|
| `chatbot:debounce:{convId}:init` | STRING (ticks) | ao invocar `KeyDelete` | lib |
| `chatbot:debounce:{convId}:time` | STRING (ticks) | ao invocar `KeyDelete` | lib |
| `chatbot:debounce:{convId}:lock` | RedLock hash | `RedLockExpiryTime` (120s) | RedLock.net |

Prefixo `chatbot:` configurável via `DebounceThrottleSettings.RedisKeysPrefix`.

---

## 5. Fluxo detalhado

### 5.1 Receive (rota HTTP)

```csharp
public async Task<ProcessMessageResponse> ReceiveAsync(ProcessMessageRequest req)
{
    var conv = await _conversationRepository.GetByIdAsync(req.ConversationId)
        ?? throw new InvalidOperationException(...);

    var userMessage = new Message {
        MessageId = Guid.NewGuid(),
        ConversationId = conv.ConversationId,
        Role = "user",
        Contents = new MessageContent { Type = "text", Text = req.Text },
        CreatedAt = DateTime.UtcNow,
        Processed = false                 // <— chave da fonte da verdade
    };
    await _messageRepository.CreateAsync(userMessage);

    // Fire & forget — a lib agenda internamente via Task.Run
    _ = _scheduler.ScheduleAsync(
        conv.ConversationId,
        sp => sp.GetRequiredService<ProcessMessageUseCase>().ProcessBatchAsync(conv.ConversationId));

    return new ProcessMessageResponse(userMessage.MessageId, ...);
}
```

Note dois pontos críticos:

1. **`_ =` na frente de `ScheduleAsync`**: a lib retorna uma `Task` que engloba um `Task.Run` interno com `Task.Delay`. Se você `await`, o request HTTP fica pendurado até o batch acabar.
2. **`sp => sp.GetRequiredService<ProcessMessageUseCase>()`**: quando o dispatch fira, ele executa num scope NOVO. Passar `() => this.ProcessBatchAsync(...)` seria bug — o scope do request já teria sido descartado, e as dependências scoped (`IMessageRepository` etc) estariam disposadas.

### 5.2 O que a lib faz por dentro

Quando `DebounceDispatcher(convId, TimeSpan.FromSeconds(3)).DispatchAsync(action)` é chamado:

1. `redlock.Create(LockKey, expiryTime: 120s)` — pega o RedLock. Se **já está preso** (batch em execução), a chamada retorna sem fazer nada.
2. `StringSet(TimeKey, currentTicks)` — marca "última tentativa foi agora".
3. Se `InitKey` está vazio, seta com os mesmos ticks. Isso é a âncora do `maxDelay` (não usamos aqui).
4. `Task.Run(() => AttemptionAsync(action, delay))` — dispara em background. **Solta o lock imediatamente ao sair do `using`.**

Dentro de `AttemptionAsync(action, delay)`:

1. `await Task.Delay(delay)` — espera os 3 segundos.
2. `redlock.Create(LockKey, ...)` — tenta pegar o lock de novo.
3. `StringGet(TimeKey)` — lê o último timestamp registrado.
4. Se `now - timeKey >= interval` (ou seja, ninguém escreveu nesse período), invoca `action`.
5. Se escreveram no meio (`timeKey > delay ago`), retorna sem invocar — a chamada mais recente já vai agendar seu próprio `AttemptionAsync`.
6. Depois de invocar, deleta `TimeKey` e `InitKey`, e libera o lock ao sair do `using`.

**A janela de exclusão** (só uma instância processa por vez) é garantida porque `action` roda **enquanto o RedLock está preso**. Novas `DispatchAsync` durante esse tempo caem no `if (!redlock.IsAcquired) return;` do passo 1.

### 5.3 Nosso `DebouncedBatchScheduler`

```csharp
public class DebouncedBatchScheduler : IBatchScheduler
{
    public Task ScheduleAsync(string key, Func<IServiceProvider, Task> action) =>
        _debounceThrottle
            .DebounceDispatcher(key, _window)
            .DispatchAsync(async () =>
            {
                using var scope = _scopeFactory.CreateScope();
                try { await action(scope.ServiceProvider); }
                catch (Exception ex) { _logger.LogError(ex, "Batch failed for {Key}", key); }
            });
}
```

Duas responsabilidades além de delegar para a lib:

1. **Cria um scope de DI fresco** para cada execução do batch (equivale ao antigo `DebounceProcessorService`).
2. **Captura exceções** — se `action` explodir, a lib deletaria `InitKey`/`TimeKey` no `finally` da própria (via `InvokeAsync`), mas nossa app continuaria funcional.

### 5.4 ProcessBatch (executa quando o debounce dispara)

```csharp
public async Task ProcessBatchAsync(string conversationId)
{
    // 1. Pega tudo que ainda não foi processado
    var pending = await _messageRepository.GetUnprocessedAsync(conversationId);
    if (pending.Count == 0) return;

    // 2. "Snapshot" implícito: cutoff = timestamp da última mensagem pendente
    var cutoff = pending[^1].CreatedAt;

    // 3. Histórico completo até o cutoff (inclui assistant messages anteriores)
    var history = await _messageRepository.GetUpToAsync(conversationId, cutoff);

    // 4. Chama IA
    var aiResponseText = await _aiService.GenerateResponseAsync(history);

    // 5. Post-check: chegou mensagem NOVA enquanto a IA processava?
    if (await _messageRepository.HasUnprocessedAfterAsync(conversationId, cutoff))
    {
        // Descarta a resposta. Reagenda EXPLICITAMENTE porque durante a execução
        // desta função o RedLock estava preso, então DispatchAsyncs que chegaram
        // no meio foram silenciosamente ignorados pela lib.
        _ = _scheduler.ScheduleAsync(conversationId,
            sp => sp.GetRequiredService<ProcessMessageUseCase>().ProcessBatchAsync(conversationId));
        return;
    }

    // 6. Marca como processadas, salva resposta, dispara webhook
    await _messageRepository.MarkProcessedAsync(pending.Select(m => m.MessageId));
    var assistantMessage = new Message { /* Role=assistant, Processed=true */ };
    await _messageRepository.CreateAsync(assistantMessage);
    await _dispatcher.DispatchAsync(assistantMessage);
}
```

**Por que `cutoff = timestamp` funciona como snapshot?**
`GetUnprocessedAsync` retorna as pendentes ordenadas por `CreatedAt`. O timestamp da última é uma marca linear. Qualquer mensagem inserida depois dessa marca terá `CreatedAt > cutoff` e será detectada pelo `HasUnprocessedAfterAsync`.

**Por que `MarkProcessedAsync` só nas do snapshot?**
Se uma nova mensagem tivesse entrado entre o post-check (retornou `false`) e o `MarkProcessedAsync`, ela teria `CreatedAt > cutoff` e não estaria em `pending`. Como usamos filtro `In(ids)`, essa mensagem continua com `Processed=false`, e o próximo batch a pega.

---

## 6. Cenários passo a passo

### 6.1 Cenário A — agrupamento em rajada

| Tempo | Evento | Estado |
|---|---|---|
| t=0.0s | POST M1 | Mongo: [M1 unproc]. `DispatchAsync` seta `InitKey/TimeKey`, agenda `AttemptionAsync(3s)`. |
| t=0.3s | POST M2 | Mongo: [M1, M2 unproc]. `DispatchAsync` atualiza `TimeKey=0.3s`, agenda outro `AttemptionAsync(3s)`. |
| t=0.7s | POST M3 | Mongo: [M1, M2, M3 unproc]. `DispatchAsync` atualiza `TimeKey=0.7s`, agenda outro `AttemptionAsync(3s)`. |
| t=3.0s | `AttemptionAsync #1` acorda | Lê `TimeKey=0.7s`. `now - time = 2.3s < 3s`. **Não invoca.** |
| t=3.3s | `AttemptionAsync #2` acorda | Lê `TimeKey=0.7s`. `now - time = 2.6s < 3s`. **Não invoca.** |
| t=3.7s | `AttemptionAsync #3` acorda | Lê `TimeKey=0.7s`. `now - time = 3.0s ≥ 3s`. **Invoca!** ProcessBatch com [M1,M2,M3]. |

### 6.2 Cenário B — mensagem chega enquanto IA processa

| Tempo | Evento | Estado |
|---|---|---|
| t=0.0s | POST M1 | Mongo: [M1 unproc]. Agenda `AttemptionAsync(3s)`. |
| t=3.0s | `AttemptionAsync` invoca | RedLock preso. `ProcessBatch` inicia: `cutoff=M1.time`, chama IA. |
| t=3.5s | POST M2 | Mongo: [M1, M2 unproc]. `DispatchAsync` tenta pegar RedLock → **falha** (preso). **Retorna sem fazer nada.** |
| t=5.0s | IA responde para [M1] | `HasUnprocessedAfterAsync(cutoff=M1.time)` → **true** (M2 tem `CreatedAt > cutoff`). |
| t=5.0s | Descarta resposta, `ScheduleAsync` de novo | RedLock ainda estava preso pelo processador; a lib libera ao sair de `InvokeAsync` **antes** desse `ScheduleAsync`, então este novo dispatch consegue pegar o lock, atualiza `TimeKey`, agenda `AttemptionAsync(3s)`. |
| t=8.0s | Novo `AttemptionAsync` invoca | ProcessBatch com [M1, M2]. Não há novos → responde, marca processados, dispara webhook. |

**Ponto crítico**: sem o `ScheduleAsync` explícito no passo 5.0s, M2 seria órfã — a lib descartou o `DispatchAsync` do t=3.5s.

---

## 7. Race conditions e mitigações

| Race | Mitigação |
|---|---|
| Duas instâncias tentam processar simultaneamente | RedLock com `RedLockExpiryTime=120s`. Só uma pega. |
| IA demora mais que `RedLockExpiryTime` | **Perigo real**: lock expira, outra instância pega. Mitigação: dimensione `RedLockExpirySeconds` > pior caso da IA. Default 120s. |
| Mensagem chega entre `GetUnprocessedAsync` e a chamada da IA | Não afeta o batch atual (não está em `pending`), mas está no Mongo. `HasUnprocessedAfterAsync` a detecta e reagenda. |
| Mensagem chega depois do post-check `false` mas antes de `MarkProcessedAsync` | Marcamos processados por lista de IDs explícita. A nova (fora da lista) fica `Processed=false`. Próximo batch a pega. |
| Instância crasha durante ProcessBatch | RedLock expira em 120s. `InitKey`/`TimeKey` continuam no Redis (só são apagados no `finally` do `InvokeAsync` da lib). Isso não é problema: a próxima `DispatchAsync` sobrescreve `TimeKey` e o ciclo reinicia. |
| `_ = ScheduleAsync(...)` gera exception não observada | `DebouncedBatchScheduler` já engloba `action` em try/catch. Falhas no próprio `DispatchAsync` (raras) são logadas pelo `TaskScheduler.UnobservedTaskException`. |

---

## 8. Configuração

`appsettings.json`:

```json
{
  "Redis": {
    "ConnectionString": "redis:6379",
    "DebounceWindowSeconds": 3,
    "RedLockExpirySeconds": 120,
    "RedisKeysPrefix": "chatbot:"
  }
}
```

Registro no `Program.cs`:

```csharp
builder.Services.AddSingleton<IConnectionMultiplexer>(_ =>
    ConnectionMultiplexer.Connect(redisConnectionString));

builder.Services.AddSingleton<IDebounceThrottle>(sp =>
{
    var mux = sp.GetRequiredService<IConnectionMultiplexer>();
    var settings = sp.GetRequiredService<IOptions<RedisSettings>>().Value;
    var lockFactory = RedLockFactory.Create(new List<RedLockMultiplexer> { new(mux) });
    return new DebounceThrottle(
        mux.GetDatabase(),
        lockFactory,
        new DebounceThrottleSettings {
            RedisKeysPrefix = settings.RedisKeysPrefix,
            RedLockExpiryTime = TimeSpan.FromSeconds(settings.RedLockExpirySeconds)
        });
});

builder.Services.AddSingleton<IBatchScheduler, DebouncedBatchScheduler>();
```

**Não** usamos `AddDistributedDebounceThrottle` da lib porque a extension method tem um bug (falta o `this` na assinatura), e o registro manual dá mais controle sobre o RedLock factory.

---

## 9. Comparação com a versão custom (`debounce.md`)

| Aspecto | Custom (RPUSH/LTRIM/SET NX EX) | Com a lib |
|---|---|---|
| Linhas de código | ~350 | ~85 |
| Chaves no Redis | `pending`, `debounce`, `processing` (3 por conv) | `:init`, `:time`, `:lock` (3 por conv, gerenciadas pela lib) |
| Fonte da verdade do pendente | Redis (`LRANGE pending`) | Mongo (`Processed=false`) |
| Snapshot | Lista de MessageIds via `LRANGE` | Timestamp (`cutoff = pending[^1].CreatedAt`) |
| Post-check | `LLEN pending > snapshot.Count` | `HasUnprocessedAfterAsync(cutoff)` |
| Commit do batch | `LTRIM pending N -1` | `MarkProcessedAsync(ids)` |
| Cancelamento in-flight | Token GUID por chamada + `GET debounce` compare | Lib silenciosamente dropa; reagendamos manualmente no post-check |
| Lock | `SET NX EX` custom | RedLock (mais robusto, expirable, com renewal opcional) |
| Scheduler | `Channel<T>` + `IHostedService` + `Task.Delay` | Lib gerencia via `Task.Run(AttemptionAsync)` |
| Job perdido se instance crasha | Sim (Channel é in-memory) | Sim (o `Task.Run` é in-memory também) |
| Determinismo | Muito alto (tudo explícito) | Alto, mas depende do comportamento da lib |

**Quando escolher a lib**: prototipagem, sistemas onde debounce é "detalhe" e não o coração do produto, times que preferem menos código para manter.

**Quando escolher o custom**: sistemas onde a lógica de cancelamento é crítica, quando você quer controle fino sobre o TTL das chaves, quando o comportamento "silenciosamente dropa DispatchAsync durante execução" é inaceitável e você prefere modelar isso explicitamente.

---

## 10. Estrutura de arquivos

```
src/
├── Chatbot.Application/
│   └── Services/
│       └── IBatchScheduler.cs          ← abstração fina, sem dependência da lib
└── Chatbot.Infrastructure/
    └── Services/
        └── DebouncedBatchScheduler.cs  ← envolve a lib, cria scope, captura exceção
```

Nenhum arquivo em `WebAPI/Services/` (o antigo `ChannelDebounceScheduler` foi removido — a lib substitui o `IHostedService` completamente).

---

## 11. Referência rápida — o que acontece em cada evento

| Evento | Chave Redis alterada | Task .NET |
|---|---|---|
| `Receive` (POST) | Mongo: insert Message; Redis: (via lib) `SET TimeKey`, `SET InitKey` se vazio | `Task.Run(AttemptionAsync)` agendado pela lib |
| `AttemptionAsync` acorda mas `TimeKey` fresco | nenhuma | nada — outro Attempt vai processar |
| `AttemptionAsync` invoca | Redis: `DEL TimeKey`, `DEL InitKey` no fim | Executa `ProcessBatchAsync` num scope novo |
| Post-check detecta nova msg | Redis: `SET TimeKey`, `SET InitKey` (novo dispatch) | Novo `AttemptionAsync` agendado |
| Batch termina com sucesso | Mongo: `UpdateMany Processed=true`, insert assistant | Webhook POST |

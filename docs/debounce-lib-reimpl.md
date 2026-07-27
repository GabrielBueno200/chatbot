# Debounce distribuído: análise da lib e reimplementação in-house

Este documento é dividido em duas partes:

- **Parte I** — dissecação linha a linha do funcionamento interno da biblioteca [`DistributedDebounceThrottle`](https://github.com/coddicat/DistributedDebounceThrottle).
- **Parte II** — reimplementação do mesmo algoritmo dentro do projeto, sem dependência do pacote NuGet, usando apenas `StackExchange.Redis`.

Se você já leu [`debounce-with-lib.md`](./debounce-with-lib.md), aqui você vai entender **por que** a lib se comporta daquele jeito, e como reproduzir o mesmo comportamento com controle total.

---

## Parte I — Como a lib funciona por dentro

### 1. Superfície pública

A lib expõe três tipos ao consumidor:

```csharp
public interface IDebounceThrottle
{
    IDispatcher ThrottleDispatcher(string dispatcherId, TimeSpan interval);
    IDispatcher DebounceDispatcher(string dispatcherId, TimeSpan interval, TimeSpan? maxDelay = null);
}

public interface IDispatcher
{
    Task DispatchAsync(Func<Task> function);
}

public class DebounceThrottleSettings
{
    public string RedisKeysPrefix { get; set; } = "debounce-throttle:";
    public TimeSpan RedLockExpiryTime { get; set; } = TimeSpan.FromSeconds(10);
}
```

O tipo `DebounceThrottle` (implementação de `IDebounceThrottle`) é uma **fábrica** — cada `DebounceDispatcher(id, interval)` retorna uma instância nova de `DebounceDispatcher` (classe interna). O padrão é: instancie a fábrica uma vez no DI e crie dispatchers por chamada.

### 2. Estado no Redis

Para cada `dispatcherId`, a lib usa **três chaves**:

| Chave | Convenção | Tipo Redis | O que guarda |
|---|---|---|---|
| `{prefix}debounce:{id}:init` | `InitKey` | STRING (ticks) | Timestamp da primeira chamada dentro da janela atual. Suporta `maxDelay`. |
| `{prefix}debounce:{id}:time` | `TimeKey` | STRING (ticks) | Timestamp da chamada mais recente. Determina se a janela ainda está "quente". |
| `{prefix}debounce:{id}:lock` | `LockKey` | RedLock (STRING com token) | Exclusão mútua entre instâncias e entre a fase de agendamento e a fase de execução. |

O prefixo padrão é `debounce-throttle:` mas é configurável.

### 3. `DispatchAsync` — o que acontece quando você chama a lib

```csharp
public async Task DispatchAsync(Func<Task> function)
{
    using (IRedLock redlock = lockFactory.CreateLock(LockKey, expiryTime: settings.RedLockExpiryTime))
    {
        if (!redlock.IsAcquired) return;

        long currentTicks = DateTime.UtcNow.Ticks;
        await database.StringSetAsync(TimeKey, currentTicks.ToString());

        string cachedInitInvokeTimeStr = await database.StringGetAsync(InitKey);
        if (!long.TryParse(cachedInitInvokeTimeStr, out long initTime))
        {
            initTime = currentTicks;
            await database.StringSetAsync(InitKey, initTime.ToString());
        }

        double initTimeDiff = TimeSpan.FromTicks(currentTicks - initTime).Ticks;

        if (maxDelay.HasValue && initTimeDiff > maxDelay.Value.Ticks)
        {
            await InvokeAsync(function);        // executa AGORA
        }
        else
        {
            long leftToMax = (long)(maxDelay.HasValue ? maxDelay.Value.Ticks - initTimeDiff : long.MaxValue);
            long delay = Math.Min(leftToMax, interval.Ticks);
            _ = Task.Run(() => AttemptionAsync(function, delay));  // agenda futuro
        }
    }
}
```

Passo a passo:

1. **Adquire o RedLock** com TTL = `RedLockExpiryTime`. Se não conseguir (outra instância está no meio de uma execução), sai silenciosamente. **Esse é o comportamento "silently drop"** que precisamos compensar no Cenário B.
2. **Atualiza `TimeKey`** com o `Ticks` atual — marca "a última tentativa foi agora".
3. **Se `InitKey` está vazio**, seta com o mesmo valor. `InitKey` só é útil se você passou `maxDelay` — ele lembra "quando começou essa rajada".
4. **Se `maxDelay` já foi excedido** (`initTimeDiff > maxDelay`), invoca **imediatamente** — evita que uma rajada infinita adie a execução para sempre.
5. **Caso contrário**, agenda um `Task.Run(AttemptionAsync)` que vai dormir por `min(intervalo, tempoRestanteAoMaxDelay)` e tentar executar depois. Note o `_ =` — fire-and-forget.
6. **Sai do `using`**, o RedLock é liberado. O lock só ficou preso durante os passos 2-5, milissegundos.

### 4. `AttemptionAsync` — o que executa depois do delay

```csharp
private async Task AttemptionAsync(Func<Task> function, long delay)
{
    await Task.Delay((int)TimeSpan.FromTicks(delay).TotalMilliseconds);

    using (IRedLock redlock = lockFactory.CreateLock(LockKey, expiryTime: settings.RedLockExpiryTime))
    {
        if (!redlock.IsAcquired) return;

        string cachedInvokeTimeStr = await database.StringGetAsync(TimeKey);
        bool timeValid = long.TryParse(cachedInvokeTimeStr, out long invokeTime);

        long currentTicks = DateTime.UtcNow.Ticks;
        double invokeTimeDiff = TimeSpan.FromTicks(currentTicks - invokeTime).Ticks;

        if (timeValid && invokeTimeDiff >= interval.Ticks)
        {
            await InvokeAsync(function);
        }
    }
}
```

Passo a passo:

1. **Dorme `delay`** — normalmente igual ao `interval` (3s no nosso caso).
2. **Adquire o RedLock**. Se falhou (outra instância está processando ou outra `Attempt` chegou primeiro), sai.
3. **Lê `TimeKey`**. Se está vazia (foi apagada porque outro attempt já invocou), sai.
4. **Compara**: se `now - TimeKey >= interval`, ninguém escreveu no meio → é seguro invocar.
5. Se `now - TimeKey < interval`, alguém chamou `DispatchAsync` durante o sleep → esta `Attempt` não invoca, porque a chamada mais recente já agendou o próprio `Attempt` que vai processar mais tarde.
6. **Enquanto `InvokeAsync(function)` executa, o RedLock permanece preso** — é essa a garantia de "só uma instância processa por vez". Novas `DispatchAsync` durante esse tempo vão falhar no passo 1 delas.
7. Ao final de `InvokeAsync`, `TimeKey` e `InitKey` são deletadas (no `finally`).

### 5. `InvokeAsync` — o cleanup

```csharp
private async Task InvokeAsync(Func<Task> function)
{
    try
    {
        await function.Invoke();
    }
    finally
    {
        await database.KeyDeleteAsync(TimeKey);
        await database.KeyDeleteAsync(InitKey);
    }
}
```

Simples: chama a função, e no `finally` limpa `TimeKey`/`InitKey`. O RedLock **não é liberado aqui** — é liberado pelo `using` que envolve o `InvokeAsync` em `AttemptionAsync`.

Se `function` levantar exceção, ela sobe para o `Task.Run` do fire-and-forget e vira uma `UnobservedTaskException` — a lib **não loga nem trata**. Cabe ao consumidor envolver o `Func<Task>` em try/catch.

### 6. Por que essa combinação de 3 chaves funciona

- `InitKey`: âncora para `maxDelay`. Sem ele, uma rajada contínua adiaria a execução para sempre.
- `TimeKey`: "quando foi a última chamada". Junto com `interval`, decide se está na hora de invocar.
- `LockKey`: exclusão mútua. Duas garantias:
  - Duas instâncias não podem chegar a `InvokeAsync` simultaneamente (RedLock só cede para uma).
  - Durante `InvokeAsync`, novas chamadas `DispatchAsync` são dropadas — o consumidor precisa lidar com isso se quiser semântica de "cancelar e regrupar".

### 7. RedLock em Redis single-instance

A lib usa `RedLock.net`, que implementa o algoritmo RedLock do Antirez. Com **um único Redis** (que é nosso caso), RedLock reduz para:

```
SET lock_key <random_token> NX PX <ttl_ms>
```

E na liberação, um script Lua ou uma sequência GET/DEL que verifica o token antes de deletar (para não deletar o lock de outro).

`StackExchange.Redis` já expõe isso via `IDatabase.LockTakeAsync(key, value, expiry)` e `LockReleaseAsync(key, value)` — que é o que usamos na reimplementação.

### 8. Bugs e limitações que descobri lendo o código

- **A extension `AddDistributedDebounceThrottle` não tem `this`** na assinatura, então o exemplo do README (`services.AddDistributedDebounceThrottle(...)`) **não compila** como escrito. Você precisa chamar como `DebounceThrottleExtensions.AddDistributedDebounceThrottle(services, ...)` ou registrar `IDebounceThrottle` manualmente (foi o que fizemos).
- **`AttemptionAsync` é `_ = Task.Run(...)` sem `await`** — se o processo cai antes do delay expirar, a mensagem some do agendador. A persistência é só no Redis (`TimeKey`), e uma próxima `DispatchAsync` seria necessária para reagendar.
- **`RedLockExpiryTime` default é 10s** — se sua função demora mais que isso, o lock expira no meio, e outra instância pode acabar processando em paralelo. Sempre dimensione > pior caso.
- **Sem log, sem métrica, sem hook** — a lib é caixa-preta. Se algo dá errado dentro de `Task.Run`, você descobre pela ausência de resultado.
- **`function.Invoke()` sem catch** — exceções viram `UnobservedTaskException`.

---

## Parte II — Reimplementação in-house

O objetivo é reproduzir o mesmo algoritmo, sem `DistributedDebounceThrottle` nem `RedLock.net`, usando só `StackExchange.Redis` (que já está no projeto). Ganhamos:

- Sem NuGet extra (e sem a dependência transitiva de RedLock.net).
- Logs próprios em pontos-chave.
- `try/catch` em volta do `action()`.
- Uma única classe (~85 linhas) que você pode ler no seu próprio repo.

### 1. Escolhas de design

| Aspecto lib | Escolha in-house | Motivo |
|---|---|---|
| `IDebounceThrottle` como fábrica | Uma única classe `DistributedDebouncer` com método `DispatchAsync(key, interval, action)` | Nosso caso tem só um "tipo" de debounce; a fábrica seria over-engineering. |
| RedLock via `RedLock.net` | `IDatabase.LockTakeAsync/LockReleaseAsync` do StackExchange.Redis | Mesma primitiva por baixo (SET NX PX + release condicional), sem dependência extra. |
| `maxDelay` opcional | Não implementado | Nosso Cenário A não precisa — a rajada natural do usuário para, não é adversarial. |
| `Func<Task>` sem tratamento de erro | Log + swallow no `catch` do `AttemptAsync` | Não queremos que falhas envenenem o `Task.Run`. |
| Sem log | Log em `AttemptAsync` sobre exceções na action | Observabilidade mínima. |

### 2. Estrutura de arquivos

```
src/Chatbot.Infrastructure/Services/
├── DebouncedBatchScheduler.cs        ← adaptador de IBatchScheduler
└── Debounce/
    └── DistributedDebouncer.cs       ← nossa reimplementação
```

`DistributedDebouncer` é o análogo de `DebounceDispatcher` da lib. `DebouncedBatchScheduler` é onde a criação de scope de DI e o wrapping da exceção do batch acontecem.

### 3. `DistributedDebouncer.DispatchAsync`

```csharp
public async Task DispatchAsync(string key, TimeSpan interval, Func<Task> action)
{
    var keys = new KeySet(_keyPrefix, key);
    var lockToken = Guid.NewGuid().ToString("N");

    if (!await _db.LockTakeAsync(keys.Lock, lockToken, _lockTtl))
    {
        return;                                        // silently drop, igual a lib
    }

    try
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        await _db.StringSetAsync(keys.Time, nowTicks); // "última chamada foi agora"

        var initValue = await _db.StringGetAsync(keys.Init);
        if (!initValue.HasValue)
        {
            await _db.StringSetAsync(keys.Init, nowTicks);
        }

        _ = Task.Run(() => AttemptAsync(keys, interval, action));  // fire-and-forget
    }
    finally
    {
        await _db.LockReleaseAsync(keys.Lock, lockToken);
    }
}
```

Diferenças em relação à lib:

- `KeySet` é um `readonly record struct` só para agrupar as três chaves com o prefixo.
- Escrevo `nowTicks` como `long` direto — o `StringSet` do StackExchange.Redis aceita `RedisValue` implicitamente convertível de `long`.
- Não implementei `maxDelay` — se precisar, adiciona um parâmetro opcional e o mesmo cálculo `min(leftToMax, interval)`.

### 4. `DistributedDebouncer.AttemptAsync`

```csharp
private async Task AttemptAsync(KeySet keys, TimeSpan interval, Func<Task> action)
{
    await Task.Delay(interval);

    var lockToken = Guid.NewGuid().ToString("N");
    if (!await _db.LockTakeAsync(keys.Lock, lockToken, _lockTtl))
    {
        return;                                        // outro instance/attempt está processando
    }

    try
    {
        var timeValue = await _db.StringGetAsync(keys.Time);
        if (!timeValue.HasValue || !long.TryParse(timeValue, out var lastTicks))
        {
            return;                                    // TimeKey já foi apagada por outra Attempt
        }

        var elapsedTicks = DateTime.UtcNow.Ticks - lastTicks;
        if (elapsedTicks < interval.Ticks)
        {
            return;                                    // alguém escreveu no meio; deixa outro Attempt processar
        }

        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Debounced action threw for {Key}", keys.Base);
        }
        finally
        {
            await _db.KeyDeleteAsync(keys.Time);
            await _db.KeyDeleteAsync(keys.Init);
        }
    }
    finally
    {
        await _db.LockReleaseAsync(keys.Lock, lockToken);
    }
}
```

Mesma estrutura da lib. Duas melhorias:

1. `try/catch` em volta de `action()` — falhas viram log em vez de `UnobservedTaskException`.
2. `KeyDeleteAsync` de `Time`/`Init` no `finally` interno — garante limpeza mesmo se `action` explode.

### 5. `LockTake` / `LockRelease` do StackExchange.Redis

Sob o capô, esses dois métodos fazem exatamente o que a lib RedLock faz num cenário single-instance:

- `LockTakeAsync(key, value, expiry)` → `SET key value NX PX <expiry_ms>` — só seta se a chave não existe, com TTL.
- `LockReleaseAsync(key, value)` → executa um script Lua interno que só apaga se o valor bater com o token. (Isso é código do driver, não código nosso — a orientação anterior de "sem Lua" se aplicava ao nosso código.)

O token GUID garante que uma instância não delete o lock de outra caso o TTL da primeira expire no meio.

### 6. `DebouncedBatchScheduler` (inalterado em relação à branch com lib)

```csharp
public Task ScheduleAsync(string key, Func<IServiceProvider, Task> action) =>
    _debouncer.DispatchAsync(key, _window, async () =>
    {
        using var scope = _scopeFactory.CreateScope();
        try   { await action(scope.ServiceProvider); }
        catch (Exception ex) { _logger.LogError(ex, "Batch failed for {Key}", key); }
    });
```

A única mudança é o campo `_debouncer` — antes tipado como `IDebounceThrottle` da lib, agora como nosso `DistributedDebouncer`. O `ProcessMessageUseCase` **não muda em nada** — ele só conhece `IBatchScheduler`.

### 7. Registro no `Program.cs`

```csharp
builder.Services.AddSingleton(sp =>
{
    var mux = sp.GetRequiredService<IConnectionMultiplexer>();
    var settings = sp.GetRequiredService<IOptions<RedisSettings>>().Value;
    var logger = sp.GetRequiredService<ILogger<DistributedDebouncer>>();
    return new DistributedDebouncer(
        mux,
        logger,
        settings.RedisKeysPrefix,
        TimeSpan.FromSeconds(settings.RedLockExpirySeconds));
});
builder.Services.AddSingleton<IBatchScheduler, DebouncedBatchScheduler>();
```

Nenhuma referência a `RedLockFactory`, `RedLockMultiplexer` ou `IDebounceThrottle`. O `csproj` de Infrastructure fica com só quatro pacotes: `Microsoft.Extensions.Configuration.Abstractions`, `Microsoft.Extensions.Options`, `MongoDB.Driver`, `StackExchange.Redis`.

### 8. Comparativo de linhas de código

| Componente | Lib (branch `feat/debounce-with-lib`) | In-house (essa branch) |
|---|---|---|
| Dispatcher | (lib externa, ~100 linhas fechadas) | `DistributedDebouncer.cs` — ~95 linhas |
| Adaptador `IBatchScheduler` | 34 linhas | 34 linhas |
| Wiring em `Program.cs` | 13 linhas (com factory RedLock) | 10 linhas |
| Pacotes NuGet extras | `DistributedDebounceThrottle`, `RedLock.net` | zero |

### 9. Como testar o comportamento

Reproduzindo o Cenário A (rajada):

1. Suba tudo (`docker compose up`) + `python3 scripts/chat.py`.
2. Digite 3 mensagens em rajada (< 3s entre elas).
3. Confira nos logs do container `api` que só houve **uma** chamada a `ProcessBatchAsync`, com `Dispatching 3 pending message(s) grouped for {convId}`.

Reproduzindo o Cenário B (mensagem in-flight):

1. Digite uma mensagem, espere ~3s, e assim que ver `Dispatching 1 pending message(s)` mande outra imediatamente.
2. Logs devem mostrar `New messages arrived during AI processing... discarding response and rescheduling`, seguido de outro `Dispatching 2 pending message(s)`.

### 10. Trade-offs versus a lib

**Ganhos:**
- Zero dependência externa nova. Só StackExchange.Redis (já usado).
- Log estruturado onde faz sentido (`DebouncedBatchScheduler.ScheduleAsync` e `AttemptAsync`).
- `try/catch` explícito na action — falhas não viram silêncio.
- Código legível e "seu" — mais fácil evoluir.
- Sem o bug de assinatura da extension `AddDistributedDebounceThrottle`.

**Perdas:**
- `maxDelay` não implementado (fácil adicionar se precisar).
- `ThrottleDispatcher` também não (a lib oferece; nós só copiamos o debounce).
- Você é responsável por manter o algoritmo — quando descobrir uma race sutil, o fix é seu, não um `dotnet add package --upgrade`.

**Quando eu escolheria a lib mesmo assim:** projetos onde a lógica de debounce é comoditizada, o time é grande, e "menos código nosso" é objetivo. Para o nosso caso — POC evoluindo para produção com Cenário B como requisito — o controle vale mais.

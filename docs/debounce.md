# Sistema de debounce distribuído para chatbot

Este documento descreve o mecanismo de debounce implementado no chatbot para agrupar mensagens do usuário antes de enviá-las ao serviço de IA. Foi escrito para que qualquer dev com conhecimento básico de Redis consiga reimplementá-lo em qualquer linguagem/framework.

---

## 1. Contexto e problema

O chatbot roda em ambiente distribuído (múltiplas instâncias atrás de um load balancer). O usuário pode enviar várias mensagens em rajada (ex: "oi", "tudo bem?", "me ajuda") em menos de 1 segundo. Sem debounce, cada mensagem geraria uma chamada separada à IA, resultando em:

- Custo desnecessário (3 chamadas em vez de 1)
- Respostas desconexas (a IA não vê o contexto completo antes de responder)
- Latência alta ao processar mensagens que serão substituídas

**Objetivo do debounce:** agrupar mensagens que chegam próximas no tempo e disparar **uma única** chamada à IA quando o usuário parar de digitar.

Existem dois cenários a resolver:

**Cenário A — Agrupamento em rajada:**
```
t=0.0s   usuário envia M1
t=0.3s   usuário envia M2
t=0.7s   usuário envia M3
t=0.7s   ← última mensagem
t=3.7s   ← 3s de silêncio depois: dispara IA com [M1, M2, M3]
```

**Cenário B — Cancelamento in-flight:**
```
t=0.0s   usuário envia M1
t=3.0s   dispara IA com [M1]
t=3.5s   usuário envia M2 ← chegou enquanto IA processava M1
t=5.0s   IA termina a resposta para [M1]
              → resposta é DESCARTADA (não persiste, não entrega)
t=6.5s   dispara IA com [M1, M2]  ← agrupa e reprocessa
t=8.0s   IA responde, resposta é entregue ao usuário
```

---

## 2. Visão geral da arquitetura

O fluxo é totalmente assíncrono. A rota HTTP retorna imediatamente (202 Accepted), o processamento acontece em background, e a resposta é entregue via webhook para um microserviço externo (que faz chegar ao usuário).

```
┌─────────┐   POST /messages    ┌──────────────────┐
│ Cliente │────────────────────▶│ ProcessMessage   │
└─────────┘                     │  .ReceiveAsync   │
                                │                  │
                                │ 1. Salva no Mongo│
                                │ 2. Enqueue Redis │
                                │ 3. Schedule Job  │
                                │ 4. Retorna 202   │
                                └────────┬─────────┘
                                         │
                                         ▼
                                ┌──────────────────┐
                                │ Debounce         │
                                │ Scheduler        │
                                │ (background)     │
                                │                  │
                                │ Task.Delay(3s)   │
                                └────────┬─────────┘
                                         │
                                         ▼
                                ┌──────────────────┐
                                │ ProcessMessage   │
                                │ .ProcessBatch    │
                                │                  │
                                │ 1. TryAcquire    │
                                │ 2. Snapshot      │
                                │ 3. Chama IA      │
                                │ 4. Post-check    │
                                │ 5a. Save+Dispatch│
                                │  ou              │
                                │ 5b. Reschedule   │
                                └────────┬─────────┘
                                         │ (5a)
                                         ▼
                                ┌──────────────────┐
                                │ Message          │
                                │ Dispatcher       │
                                │                  │
                                │ POST webhook     │
                                └────────┬─────────┘
                                         │
                                         ▼
                                ┌──────────────────┐
                                │ Microserviço     │
                                │ externo (entrega │
                                │ ao usuário)      │
                                └──────────────────┘
```

---

## 3. Tecnologias

| Componente | Papel |
|---|---|
| **MongoDB** | Persistência das mensagens (fonte de verdade para histórico) |
| **Redis** | Estado transiente do debounce (fila, timer, lock) |
| **Background worker** | Executa a lógica de processamento após o timer expirar (implementado com `Channel<T>` + `IHostedService`, mas pode ser Hangfire, Sidekiq, Celery, etc.) |
| **HTTP Webhook** | Entrega da resposta da IA ao microserviço externo |

**Por que Redis?**
- Precisamos coordenar múltiplas instâncias (não dá pra guardar timer em memória de uma instância só)
- Precisamos de operações atômicas simples (INCR, SET NX, LTRIM) que Redis oferece nativamente
- Baixa latência (<1ms) — o hot path do debounce chama Redis várias vezes por request

---

## 4. Modelo de dados no Redis

Quatro chaves por conversa (todas com prefixo `chatbot:` pra não conflitar com outras apps que usem o mesmo Redis):

| Chave | Tipo | TTL | Propósito |
|---|---|---|---|
| `chatbot:pending:{convId}` | Lista (List) | sem TTL, expira por trim | Fila ordenada de IDs de mensagens do usuário **ainda não respondidas**. Serve tanto como o "batch" a ser processado quanto como sinal de detecção de novas mensagens durante processamento. |
| `chatbot:debounce:{convId}` | String | `window + 30s` (33s) | Guarda o **token** da mensagem mais recente. Cada nova mensagem sobrescreve com um token novo. Funciona como um "timer distribuído": jobs verificam se seu token ainda é o atual antes de processar. |
| `chatbot:processing:{convId}` | String | `120s` | Lock exclusivo. Garante que **só uma instância** processa uma dada conversa por vez. Adquirido via `SET NX EX`. |

**Nomenclatura de token:** um GUID (`Guid.NewGuid().ToString("N")`) gerado em cada enqueue. Não precisa ser criptograficamente seguro, só único.

---

## 5. Comandos Redis usados (glossário)

Se você tem só conhecimento básico de Redis, aqui está o que precisa saber:

| Comando | O que faz |
|---|---|
| `RPUSH key value` | Append no final de uma lista. Cria a lista se não existir. Retorna o novo tamanho. |
| `LRANGE key start stop` | Lê elementos da lista pelo índice (0-based, `-1` = último). `LRANGE key 0 -1` lê a lista inteira. |
| `LLEN key` | Retorna o tamanho da lista. O(1). |
| `LTRIM key start stop` | **Modifica** a lista pra conter só os índices [start..stop]. Ex: `LTRIM key 3 -1` remove os 3 primeiros. |
| `SET key value EX seconds` | Define uma string com TTL em segundos. Sobrescreve se já existe. |
| `SET key value EX seconds NX` | Igual, mas **só define se a chave não existir** (`NX` = Not eXists). Usado pra lock. Retorna nil se falhar. |
| `GET key` | Lê uma string. Retorna nil se não existir. |
| `DEL key` | Deleta a chave. |
| `EXPIRE key seconds` | Define/atualiza TTL de uma chave existente. |

Todos são operações O(1) exceto `LRANGE`/`LTRIM` que são O(N) na parte tocada.

---

## 6. Fluxo detalhado

### 6.1 Receive — quando uma mensagem chega (`POST /messages`)

Executado pelo `ProcessMessageUseCase.ReceiveAsync`.

```
INPUT:  conversationId, text
OUTPUT: messageId, 202 Accepted (retornado imediatamente ao cliente HTTP)
```

**Passos:**

1. **Valida conversa** — busca em Mongo, 404 se não existir.
2. **Persiste mensagem do usuário** — insere em Mongo com `role="user"`, `MessageId=guid`, `CreatedAt=now`.
3. **Enqueue no Redis** (`EnqueueAsync`):
   ```
   token = generateGuid()
   RPUSH  chatbot:pending:{convId}  {messageId}
   SET    chatbot:debounce:{convId} {token} EX {windowSeconds + 30}
   ```
   Executar as duas operações num batch/pipeline reduz round-trips.
   O TTL do debounce é `window + 30s` pra dar folga: se por qualquer motivo o job atrasar (fila cheia, GC pause, etc.), a chave ainda estará viva quando ele acordar.
4. **Agenda job** — envia `(convId, token)` pra fila de jobs (o "debounce scheduler").
5. **Retorna 202** — não espera nada.

**Ponto crítico:** salve no Mongo **antes** do RPUSH. Se falhar entre os dois, a única consequência é que a mensagem existe no histórico mas nunca é processada — que ainda é reparável (job manual, retry). Se fosse o contrário (RPUSH antes de salvar), o processamento buscaria uma mensagem inexistente e daria erro estranho.

---

### 6.2 Debounce Scheduler — o "timer" em background

Executado por um worker/background service (uma instância por processo, mas múltiplos processos rodando em paralelo estão OK).

**Contrato:** recebe `(convId, token)` na fila de jobs. Para cada job:

```
async job(convId, token) {
    await sleep(windowSeconds + smallBuffer)  // ex: 3s + 200ms
    await ProcessMessageUseCase.ProcessBatchAsync(convId, token)
}
```

Rode cada job como Task/goroutine independente — múltiplas conversas devem processar em paralelo. **Não serialize por instância**; a serialização por conversa vem do lock Redis (etapa 6.3).

**Escolha de tecnologia:** aqui usamos `System.Threading.Channels` + `IHostedService`. Equivalentes:
- Node/TypeScript: BullMQ, agenda
- Python: Celery + delayed tasks, RQ
- Go: goroutines + `time.After`, Machinery, Asynq
- Ruby: Sidekiq com `perform_in`
- Qualquer coisa que faça "executa isso daqui a N segundos, resiliente a restart"

Se a instância cair antes do `sleep` terminar, o job é perdido — mas isso é **recuperável** porque quando outra mensagem chegar (a próxima vez que o usuário digitar), o novo enqueue reseta o token e agenda outro job. Se não vier mais nada, as mensagens ficam órfãs no `pending`. Para produção, use uma fila persistente (Redis Streams, BullMQ, etc.).

---

### 6.3 ProcessBatch — o cérebro

Executado pelo `ProcessMessageUseCase.ProcessBatchAsync` numa scope de DI nova.

```
INPUT:  convId, tokenAgendado
OUTPUT: nenhum (efeito colateral: salva mensagem da IA + dispatch)
```

**Passos:**

#### Passo 1 — Tentar adquirir processamento (`TryAcquireProcessingAsync`)

Três checagens em ordem:

```
tokenAtual = GET chatbot:debounce:{convId}
if tokenAtual != tokenAgendado:
    return null   // sou stale; um job mais recente vai processar
```

Isso implementa a semântica de debounce: se uma mensagem mais nova chegou entre meu enqueue e meu wake-up, ela sobrescreveu o debounce key com um token novo. Meu token virou stale → eu abro mão, o job dela vai processar.

```
lockAdquirido = SET chatbot:processing:{convId} 1 EX 120 NX
if !lockAdquirido:
    return null   // outra instância já está processando
```

`SET NX` é a forma canônica de fazer distributed lock simples em Redis. O TTL de 120s é o fail-safe: se a instância que adquiriu o lock morrer no meio, o lock some sozinho depois de 2 minutos. Ajuste conforme o tempo máximo esperado de uma chamada à IA.

```
ids = LRANGE chatbot:pending:{convId} 0 -1
if ids.empty:
    DEL chatbot:processing:{convId}   // libera lock que não vou usar
    return null
```

Se por algum motivo o pending está vazio (mensagens já processadas por outro job), libera e sai.

**Retorna:** `snapshot = { debounceToken, messageIds: [id1, id2, ...] }`

---

#### Passo 2 — Buscar histórico do Mongo (protegido)

```
allHistory = mongo.getByConversationId(convId)   // ordenado por CreatedAt
lastId = snapshot.messageIds[-1]
lastIdx = allHistory.findLastIndex(m => m.id == lastId)
historyForAi = allHistory[0 .. lastIdx]          // inclusive
```

**Por que cortar em `lastIdx`?** Corrida rara: uma mensagem nova pode ter chegado (e sido salva no Mongo) entre o snapshot do Redis e a leitura do Mongo. Se você mandar o histórico "inteiro" pra IA, estaria incluindo uma mensagem que não está no seu snapshot. Cortar em `lastIdx` garante coerência: só mensagens até a última do snapshot vão pra IA.

---

#### Passo 3 — Chamar a IA

```
aiResponseText = aiService.generateResponse(historyForAi)
```

Isso pode demorar 1–10s. Durante esse tempo, outras mensagens podem chegar via `Receive` — que é ok, elas vão no `pending` normalmente e o post-check detecta.

---

#### Passo 4 — Post-check: chegou mensagem nova?

```
currentLen = LLEN chatbot:pending:{convId}
if currentLen > snapshot.messageIds.length:
    // chegou msg nova durante a IA → descarta resposta
    latestToken = GET chatbot:debounce:{convId}
    if latestToken != null:
        scheduler.schedule(convId, latestToken)   // reagenda
    return   // não persiste, não faz dispatch
```

**Este é o coração do Cenário B.** Não usamos cancellation token cruzando instâncias, não usamos Pub/Sub. Simplesmente comparamos o tamanho atual do `pending` com o tamanho do snapshot. Como `Receive` só faz `RPUSH` (append), qualquer diferença > snapshot significa que chegou algo novo.

**Por que reagendar aqui?** Race sutil: se o job da mensagem nova (M2) já disparou enquanto ainda estávamos com o lock, ele tentou adquirir, falhou (lock ocupado), e voltou null. Se ninguém reagendar, M2 fica órfão. Como o processor sempre reagenda ao descartar, garantimos retry.

O reagendamento pega o **token atual** (não o do snapshot), pra ficar consistente com o que está no Redis.

---

#### Passo 5 — Salvar e entregar (happy path)

```
assistantMessage = {
    messageId: guid(),
    conversationId: convId,
    role: "assistant",
    contents: { type: "text", text: aiResponseText },
    createdAt: now()
}
mongo.create(assistantMessage)

// Complete: remove do pending as mensagens do snapshot
LTRIM chatbot:pending:{convId} {snapshot.messageIds.length} -1

// Dispatch: entrega ao microserviço externo
dispatcher.dispatch(assistantMessage)   // POST webhook
```

**Por que `LTRIM {N} -1`?** LTRIM mantém os índices [N..fim]. Como o `pending` está ordenado por chegada e novas mensagens vão pro final, os N primeiros elementos são exatamente os do snapshot. Ao trimar de N até o fim, removemos só o que nós processamos, preservando qualquer coisa que tenha chegado depois.

**Nota:** a chave `chatbot:debounce:{convId}` **não é deletada aqui**. Deixamos expirar via TTL (~33s). Se deletássemos, correríamos o risco de apagar o token de uma mensagem que chegou entre o `HasNewMessages` (retornou false) e o momento do delete. Aceitar a stale key não causa problema, porque qualquer job stale que dispare depois vai encontrar `pending` vazio e sair silenciosamente.

---

#### Passo 6 — Sempre libera o lock

```
finally:
    DEL chatbot:processing:{convId}
```

Sempre. Mesmo em exceção, erro do Mongo, timeout da IA. Se você esquecer o `finally`, um erro deixaria o lock preso por 120s (o TTL), bloqueando processamento novo pra essa conversa até expirar.

---

## 7. Cenários passo a passo

### Cenário A — Agrupamento em rajada

Usuário envia M1, M2, M3 em <1s (window=3s).

| t | Evento | Estado Redis |
|---|---|---|
| 0.0s | Receive(M1) | `pending=[m1]`, `debounce=X1`, job(X1) agendado |
| 0.3s | Receive(M2) | `pending=[m1,m2]`, `debounce=X2` (sobrescreve X1), job(X2) agendado |
| 0.7s | Receive(M3) | `pending=[m1,m2,m3]`, `debounce=X3`, job(X3) agendado |
| 3.2s | job(X1) acorda, TryAcquire(X1) | `GET debounce = X3 ≠ X1` → retorna null, nada acontece |
| 3.5s | job(X2) acorda, TryAcquire(X2) | `X3 ≠ X2` → null |
| 3.9s | job(X3) acorda, TryAcquire(X3) | `X3 == X3` ✓, SET NX processing ✓, snapshot=[m1,m2,m3] |
| 3.9s | ProcessBatch chama IA com [m1,m2,m3] | IA processa (2s) |
| 5.9s | Post-check: `LLEN pending = 3 == snapshot.count` ✓ | salva assistant msg, LTRIM 3 -1 → `pending=[]`, dispatch webhook, libera lock |

**Resultado:** 1 chamada à IA, 1 resposta agrupada, 3 chamadas evitadas.

---

### Cenário B — Cancelamento in-flight

Usuário envia M1, IA começa a processar, M2 chega no meio.

| t | Evento | Estado Redis |
|---|---|---|
| 0.0s | Receive(M1) | `pending=[m1]`, `debounce=X1`, job(X1) agendado |
| 3.2s | job(X1) acorda, TryAcquire(X1) ✓ | `processing=1` (lock), snapshot=[m1] |
| 3.2s | Chama IA com [m1] | IA processando... |
| 4.0s | Receive(M2) chega | `pending=[m1,m2]`, `debounce=X2`, job(X2) agendado |
| 5.0s | job(X2) acorda em algum momento | Se antes de 6.2s: TryAcquire falha no lock → null (M2 fica só no pending por enquanto) |
| 6.2s | IA termina resposta pra [m1] | Post-check: `LLEN=2 > snapshot.count=1` → descarta |
| 6.2s | Reagenda com token atual | `GET debounce = X2` → schedule(convId, X2) |
| 6.2s | Libera lock | `DEL processing` |
| 9.4s | job(X2) reagendado acorda, TryAcquire(X2) ✓ | Lock livre, snapshot=[m1,m2] |
| 9.4s | Chama IA com [m1,m2] | IA processa |
| 11.5s | Post-check: `LLEN=2 == 2` ✓ | Salva, LTRIM 2 -1 → `pending=[]`, dispatch, libera lock |

**Resultado:** resposta descartada foi consumo perdido de IA (não tem como saber sem chamar), mas nunca chegou ao usuário. A resposta final considera M1+M2 juntos.

---

## 8. Race conditions consideradas

| Race | Solução |
|---|---|
| Job stale (mensagem mais nova sobrescreveu o token) | Comparação de token no `TryAcquire`. Job stale vira no-op. |
| Duas instâncias tentando processar a mesma conversa | Lock via `SET NX` na chave `processing:{convId}`. |
| Mensagem nova entre `HasNewMessages()==false` e o commit | Aceito. LTRIM só remove os N primeiros, então a nova (que está no final) fica preservada. O job stale dela vai eventualmente processá-la. |
| Job da mensagem nova bate no lock ainda ocupado e é dropado | O processor atual, ao descartar por new-message, reagenda com o token atual. Garante retry. |
| Instância morre com o lock adquirido | TTL de 120s no lock. Depois, outra instância pode adquirir. Ajuste o TTL >= tempo máximo esperado da IA. |
| Instância morre antes do `sleep` do job terminar | Job perdido. Mitigação: qualquer nova mensagem dispara um novo job. Se não houver, mensagens ficam órfãs (aceitável em POC; para produção use fila persistente). |
| Mensagem no Redis mas ainda não no Mongo | Impossível pela ordem em `Receive` (Mongo primeiro, Redis depois). |
| Mensagem chegou depois do snapshot mas antes de carregar Mongo history | `historyForAi = allHistory[0..lastIdx]` corta o histórico até a última msg do snapshot. |

---

## 9. Configuração recomendada

```json
{
  "Redis": {
    "ConnectionString": "redis:6379",
    "DebounceWindowSeconds": 3,       // janela de silêncio antes de disparar
    "ProcessingLockSeconds": 120      // TTL do lock, deve ser >= max tempo da IA
  }
}
```

**Como escolher `DebounceWindowSeconds`:**
- Muito curto (< 1s): agrupa pouco, sobrecarga da IA
- Muito longo (> 10s): usuário sente latência mesmo em turno único
- Sweet spot: 2–4s pra chat em texto, 1–2s pra voz

**Como escolher `ProcessingLockSeconds`:**
- Deve ser maior que o tempo máximo esperado de uma chamada à IA (com margem 2x)
- Se você espera respostas em até 30s no p99, ponha 60–120s
- Muito baixo → risco de duplo processamento em latência anormal
- Muito alto → recuperação lenta se uma instância crashar

---

## 10. Roteiro para implementar em outra linguagem

Seguindo essa ordem, você tem um MVP funcional:

1. **Setup Redis** — subir uma instância local, conectar via qualquer client.
2. **Modelo de dados** — definir as 3 chaves (`pending`, `debounce`, `processing`) e um método utilitário pra montar o nome (`chatbot:tipo:{convId}`).
3. **Enqueue** — função que faz `RPUSH` + `SET EX` num pipeline e retorna o token gerado.
4. **Fila de jobs** — escolher tecnologia (Celery, BullMQ, Sidekiq, goroutine simples). Contrato: recebe `(convId, token)`, dorme `window+buffer`, chama `ProcessBatch`.
5. **TryAcquire** — função que faz GET (compara token) + SET NX EX + LRANGE, retorna snapshot ou null.
6. **HasNewMessages** — função que faz LLEN e compara com snapshot.count.
7. **Complete** — LTRIM começando do índice `snapshot.count`.
8. **ReleaseLock** — DEL da chave processing (sempre em finally).
9. **ProcessBatch** — orquestra os passos 5 → busca Mongo → chama IA → 6 → salva/reagenda → 7 → dispatcher → 8.
10. **Dispatcher** — POST simples para uma URL configurável, com try/catch (não deve derrubar o processamento se o webhook falhar).
11. **Testar** — Cenário A (rajada de 3 msgs) e Cenário B (msg durante IA).

**Não implemente:**
- Pub/Sub para cancelamento de request (agrega complexidade sem valor pra este design)
- Long polling / SSE (a entrega é via webhook)
- Cancellation tokens cruzando instâncias
- Lua scripts (o design foi pensado pra não precisar; se você achar que precisa, revise a lógica)

---

## 11. Estrutura de arquivos no projeto atual

```
src/
├── Chatbot.Domain/                    # entidades puras (Message, Conversation)
├── Chatbot.Application/
│   ├── Services/
│   │   ├── IAIService.cs              # abstração da IA (Groq/OpenAI/etc)
│   │   ├── IConversationDebouncer.cs  # contrato do debounce
│   │   ├── IDebounceScheduler.cs      # contrato do agendador
│   │   └── IMessageDispatcher.cs      # contrato de entrega
│   └── UseCases/
│       └── ProcessMessage/
│           ├── ProcessMessageUseCase.cs   # ReceiveAsync + ProcessBatchAsync
│           ├── ProcessMessageRequest.cs
│           └── ProcessMessageResponse.cs
├── Chatbot.Infrastructure/
│   ├── Services/
│   │   ├── GroqAIService.cs
│   │   ├── RedisConversationDebouncer.cs   # implementação com StackExchange.Redis
│   │   └── HttpMessageDispatcher.cs        # POST no webhook
│   └── Settings/
│       ├── RedisSettings.cs
│       └── MessageDispatcherSettings.cs
└── Chatbot.WebAPI/
    ├── Controllers/ConversationController.cs
    ├── Services/ChannelDebounceScheduler.cs   # Channel + BackgroundService
    └── Program.cs                             # DI wiring
```

---

## 12. Referências rápidas

**Todas as operações Redis por conversa em uma tabela:**

| Operação | Comando(s) Redis | Quando |
|---|---|---|
| Enfileirar msg | `RPUSH pending:{c} {id}` + `SET debounce:{c} {token} EX 33` | Cada `Receive` |
| Verificar se sou o job mais recente | `GET debounce:{c}` → comparar com meu token | Início do `ProcessBatch` |
| Adquirir lock | `SET processing:{c} 1 EX 120 NX` | Início do `ProcessBatch` |
| Snapshot | `LRANGE pending:{c} 0 -1` | Início do `ProcessBatch` |
| Detectar novas msgs | `LLEN pending:{c}` → comparar com `snapshot.count` | Após IA responder |
| Reagendar (post-check falhou) | `GET debounce:{c}` + enfileirar novo job | Quando detecta novas msgs |
| Commit (post-check ok) | `LTRIM pending:{c} {N} -1` | Após IA responder com sucesso |
| Liberar lock | `DEL processing:{c}` | Sempre em `finally` |

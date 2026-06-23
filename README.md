# Saiga AI for Space Station 14 — module

A local‑LLM AI agent for **Space Station 14** (tested on the **Monolith** fork). It plays a
character: talks, walks (with simple wall‑avoidance), uses its hands (pick up, drop, throw, pull,
store in a bag, build a wall). The "brain" is a local model (**Saiga / Gemma 2**) served by
**Ollama** — no cloud, runs on your own GPU.

This repo is the **integration module** (a handful of source files + a guide). You add it on top of
a Space Station 14 / Monolith checkout. Full design notes: [`SAIGA_RESEARCH.md`](SAIGA_RESEARCH.md).

> Русская версия — ниже (раздел «🇷🇺 Русский»).

---

## ✨ Features
- **Conversation** — reacts to nearby speech, short memory, grounded against hallucination.
- **Movement** — follow you / walk to a pointed spot / walk to a named item; local obstacle avoidance.
- **Hands** — pick up · drop · throw · pull · store in backpack · swap hands.
- **Building (stage 1)** — "build a wall" + point at a tile → places a girder using held steel.
- **Headless AI client** — runs without rendering, freeing VRAM for the model.
- **Per‑player inference** — each AI character can run its model on its own machine; the server only
  orchestrates (no model on the server).

## 📁 What's in this module
```
Content.Server/_Mono/Saiga/        # server brain, NPC, manager, Tao appearance
Content.Client/_Mono/SaigaAgent/   # client agent (movement, hands, autojoin)
Content.Shared/_Mono/Saiga/        # CVars + network events
Resources/Prototypes/_Mono/...     # saiga_ai.yml (entities), saiga_htn.yml (HTN)
```

---

## 🇬🇧 English — Install

### 0. Requirements
- A Space Station 14 build you can compile — the **Monolith** fork is recommended
  (`https://github.com/Forge-Station/Monolith`). **.NET 10 SDK**, **git**.
- NVIDIA GPU recommended (~6 GB+ VRAM for a 9B model). CPU works but is slow.

### 1. Install Ollama + the model
```bash
curl -fsSL https://ollama.com/install.sh | sh        # Linux (or pacman -S ollama-cuda on Arch)
sudo systemctl enable --now ollama
ollama pull hf.co/QuantFactory/saiga_gemma2_9b-GGUF:Q4_K_S   # ≈5.5 GB
ollama ps                                            # PROCESSOR should read ~100% GPU
```

### 2. Drop the module into your build
Copy the four directories from this repo into the **root of your Monolith checkout**, keeping the
paths (they go next to the existing `Content.Server`, `Content.Client`, … folders):
```bash
cp -r Content.Server/_Mono/Saiga        <MONOLITH>/Content.Server/_Mono/Saiga
cp -r Content.Client/_Mono/SaigaAgent   <MONOLITH>/Content.Client/_Mono/SaigaAgent
cp -r Content.Shared/_Mono/Saiga        <MONOLITH>/Content.Shared/_Mono/Saiga
cp -r Resources/Prototypes/_Mono        <MONOLITH>/Resources/Prototypes/_Mono   # merge
```

### 3. Two small manual edits
The only manager that needs registering is `SaigaManager`.

**`Content.Server/IoC/ServerContentIoC.cs`** — add the using and one registration:
```csharp
using Content.Server._Mono.Saiga; // add near the other usings
// ... inside the registration method, next to the other IoCManager.Register<...>():
IoCManager.Register<SaigaManager>(); // Saiga
```

**`Content.Server/Entry/EntryPoint.cs`** — add the using and initialize it:
```csharp
using Content.Server._Mono.Saiga; // add near the other usings
// ... in the init block where other managers call .Initialize():
IoCManager.Resolve<SaigaManager>().Initialize(); // Saiga
```

Everything else (systems) auto‑registers.

### 4. Configure
In `bin/Content.Server/server_config.toml`:
```toml
[saiga]
enabled = true
model   = "hf.co/QuantFactory/saiga_gemma2_9b-GGUF:Q4_K_S"
num_ctx = 2048
num_gpu = -1   # -1 = let Ollama decide (safe); a fixed number forces more GPU layers (can OOM)
```

### 5. Run (three terminals)
```bash
# 1. server
dotnet run --project Content.Server
# 2. your client
dotnet run --project Content.Client -- --connect --username YourName
# 3. the AI client (headless, joins by itself)
dotnet run --project Content.Client -- --headless --connect --username SaigaAI \
  --cvar saiga.agent.autostart=true --cvar res.texturepreloadingenabled=false
```
Walk up to the AI character and talk in **Say**.

### 6. Commands it understands
| Say near it | Action |
|---|---|
| "что ты видишь?" | lists what it actually sees |
| "иди за мной" / "стой" | follow / stop |
| "подойди к \<item\>" / "возьми \<item\>" | walk to / pick up a named item |
| "брось" / "урони" / "тащи \<item\>" | throw / drop / pull |
| "убери в сумку" / "смени руку" | store in backpack / swap hand |
| "построй стену" + point at a tile | place a girder (needs steel in hand) |

### 7. Per‑player inference (decentralized)
On an AI client, point the model at that player's own machine:
```bash
--cvar saiga.agent.endpoint=http://<player-ollama>:11434 --cvar saiga.agent.num_gpu=-1
```
The server forwards that player's requests there (server CVar `saiga.allow_client_endpoint`).

---

## 🇷🇺 Русский — Установка

### 0. Требования
- Компилируемая сборка Space Station 14 — рекомендуется форк **Monolith**
  (`https://github.com/Forge-Station/Monolith`). **.NET 10 SDK**, **git**.
- Желательна видеокарта NVIDIA (~6 ГБ+ VRAM под 9B). На CPU работает, но медленно.

### 1. Установить Ollama и модель
```bash
curl -fsSL https://ollama.com/install.sh | sh        # Linux (на Arch: pacman -S ollama-cuda)
sudo systemctl enable --now ollama
ollama pull hf.co/QuantFactory/saiga_gemma2_9b-GGUF:Q4_K_S   # ≈5.5 ГБ
ollama ps                                            # PROCESSOR должен быть ~100% GPU
```

### 2. Положить модуль в свою сборку
Скопируй четыре папки из этого репо в **корень своего Monolith**, сохранив пути (рядом с
существующими `Content.Server`, `Content.Client`, …):
```bash
cp -r Content.Server/_Mono/Saiga        <MONOLITH>/Content.Server/_Mono/Saiga
cp -r Content.Client/_Mono/SaigaAgent   <MONOLITH>/Content.Client/_Mono/SaigaAgent
cp -r Content.Shared/_Mono/Saiga        <MONOLITH>/Content.Shared/_Mono/Saiga
cp -r Resources/Prototypes/_Mono        <MONOLITH>/Resources/Prototypes/_Mono   # слить
```

### 3. Две ручные правки
Регистрации требует только менеджер `SaigaManager`.

**`Content.Server/IoC/ServerContentIoC.cs`** — добавь using и одну строку регистрации:
```csharp
using Content.Server._Mono.Saiga; // рядом с другими using
// ... внутри метода регистрации, рядом с другими IoCManager.Register<...>():
IoCManager.Register<SaigaManager>(); // Saiga
```

**`Content.Server/Entry/EntryPoint.cs`** — добавь using и инициализацию:
```csharp
using Content.Server._Mono.Saiga; // рядом с другими using
// ... в блоке инициализации, где другие менеджеры зовут .Initialize():
IoCManager.Resolve<SaigaManager>().Initialize(); // Saiga
```

Всё остальное (системы) регистрируется само.

### 4. Настроить
В `bin/Content.Server/server_config.toml`:
```toml
[saiga]
enabled = true
model   = "hf.co/QuantFactory/saiga_gemma2_9b-GGUF:Q4_K_S"
num_ctx = 2048
num_gpu = -1   # -1 = Ollama сама (безопасно); фикс. число форсит больше слоёв на GPU (риск OOM)
```

### 5. Запуск (три терминала)
```bash
# 1. сервер
dotnet run --project Content.Server
# 2. твой клиент
dotnet run --project Content.Client -- --connect --username ТвоёИмя
# 3. ИИ-клиент (headless, заходит сам)
dotnet run --project Content.Client -- --headless --connect --username SaigaAI \
  --cvar saiga.agent.autostart=true --cvar res.texturepreloadingenabled=false
```
Подойди к ИИ-персонажу и говори в **Say**.

### 6. Что понимает
| Скажи рядом | Действие |
|---|---|
| «что ты видишь?» | перечислит, что реально видит |
| «иди за мной» / «стой» | идти за / стоять |
| «подойди к \<предмет\>» / «возьми \<предмет\>» | подойти / взять |
| «брось» / «урони» / «тащи \<предмет\>» | метнуть / выронить / тащить |
| «убери в сумку» / «смени руку» | в рюкзак / сменить руку |
| «построй стену» + указать на тайл | поставить каркас (нужна сталь в руке) |

### 7. Инференс на стороне игрока
На ИИ-клиенте укажи Ollama самого игрока:
```bash
--cvar saiga.agent.endpoint=http://<ollama-игрока>:11434 --cvar saiga.agent.num_gpu=-1
```
Сервер шлёт запросы этого игрока туда (серверный CVar `saiga.allow_client_endpoint`).

---

## ⚠️ Notes / Заметки
- Module code here is provided under the **MIT** license (see `LICENSE`). The Space Station 14 /
  Monolith projects you add it to keep their own licenses (MIT / AGPL / MPL / CC‑BY‑SA).
  Код модуля — под **MIT**; SS14/Monolith сохраняют свои лицензии.
- Botting on third‑party servers is usually against the rules — use your own server or get
  permission. Ботоводство на чужих серверах обычно запрещено — только свой сервер / с разрешения.

## 🙏 Credits
- Space Station 14 — space-wizards. · Monolith — Forge-Station. · Saiga models — IlyaGusev, GGUF by
  QuantFactory, served via Ollama.

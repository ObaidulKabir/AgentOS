# 0066 — Media services sit behind one port, and the files they make are stored by hash outside the database

| Field | Value |
|---|---|
| Status | Accepted (2026-12-31), with the answers under "Questions decided". Nothing is built |
| Date | 2026-12-31 |
| Affects | AOL §4.2 (a new autonomy verb), §5.2 (built-in types), capabilities; Domain Model §7.4 (artifacts), §13 (commands and events); Runtime §9 (gateways), §15.1 (artifact store) |
| Builds on | [ADR-0007](0007-hierarchical-reserve-commit-budgets.md) (reserve, then settle), [ADR-0014](0014-durable-steps-journal-and-reconciliation.md) (journal before sending), [ADR-0041](0041-artifact-references-and-versions.md) (results pinned by hash), [ADR-0055](0055-a2a-agent-gateway.md) (following a long job), [ADR-0056](0056-approvals-and-questions-to-people.md) (stored commands wait for a person), [ADR-0060](0060-image-input.md) (bytes sent inline), [ADR-0061](0061-dependency-policy.md) (packages), [ADR-0065](0065-typed-results.md) (the `format` mark) |
| DevWeave | AOS-ADR-0066-GENERATED-MEDIA, for AOS-REQ-FILE-RESULTS, AOS-REQ-GENERATE-IMAGE, AOS-REQ-GENERATE-AUDIO and AOS-REQ-GENERATE-VIDEO |
| Reversibility | Costly |

## Context

The owner wants applications that make pictures, speech, music and short videos from a prompt. Read in the code on 2026-12-31:

| What exists today | Effect |
|---|---|
| A result is text in `kernel.artifact.content`, and a command holds at most 65,536 characters | A picture has nowhere to go |
| The MCP gateway keeps only the text parts of a tool's answer | A tool that returns a picture loses it |
| Money is reserved from token counts | A picture, a second of video or a song has another unit |
| A step ends within one call, except for work given to an outside agent (ADR-0055) | A video that takes minutes needs the second way |
| Outside work whose sending was cut off is `Held`, and no command ends that state | "A person decides" is written down, and a person cannot do it |

The Domain Model already foresees files. §7.4 (locked) gives an artifact version a `contentRef`, "a content address in object storage", and its type a media type. The project's binding specification `storage.object` is S3-compatible.

### What the services offer

Read on 2026-12-31. Facts marked * were read only through a summary of a long page. They must be read again in full before an adapter is built.

| | Pictures | Speech | Music | Video |
|---|---|---|---|---|
| **Google** | [Image models](https://aistudio.google.com/docs/image-generation), PNG and JPEG, can change a given picture | [Speech models](https://aistudio.google.com/docs/speech-generation), WAV, 30 prebuilt voices | [Lyria](https://aistudio.google.com/docs/music-generation), MP3 and WAV. The length is asked for in the prompt | [Omni](https://aistudio.google.com/docs/omni), MP4, 3 to 15 seconds, can start from a picture |
| How it comes back | Inside the answer | Inside the answer | Not checked | Inside the answer, or as a background job with a link* |
| Mark in the file | SynthID | Not stated | SynthID*; C2PA for one model* | SynthID* |
| **OpenAI** | [Image models](https://developers.openai.com/api/docs/guides/image-generation), PNG, JPEG and WebP, inside the answer. No mark is stated on the part we read | [Current speech models close on 2027-01-06](https://developers.openai.com/api/docs/guides/text-to-speech) | Not checked | [Closed on 2026-09-24](https://developers.openai.com/api/docs/deprecations), no one-to-one replacement |

What follows for the design:

- **No page we read documents a key that lets a service recognise a repeated order.** AgentOS must assume that sending twice means paying twice.
- **Services close within months.** An application must not name one.
- **Prices use different units**, and token prices depend on size and quality in ways that change with each model.

## Decision

**A step that makes a picture, sound or video places one admitted order with a media service, behind a port of its own. The file is copied into AgentOS storage under its hash, checked, and published as a small record that names it. The highest price is reserved before anything is sent, and an order that may have been received is never repeated unnoticed.**

### 1. What an author writes

```aol
capability DrawPoster(idea: Text) -> Image {
  effects none
  makes { format png  width 1024  height 1024 }
}

capability Narrate(script: Text) -> Audio {
  effects none
  makes { format wav  voice narrator  length 60 sec }
}

capability Animate(idea: Text, first: Image) -> Video {
  effects none
  makes { format mp4  width 1280  height 720  length 8 sec }
}

agent Illustrator {
  role "You draw flat, friendly posters with few colours."
  provides DrawPoster
  autonomy {
    allow generate
    allow publish
  }
}
```

`Image`, `Audio` and `Video` are new built-in types. A value of one is a file.

| Option for the settings | For and against |
|---|---|
| **A. A `makes` clause on the capability** | Reads like the existing `limits` of a workspace. The compiler can check every setting |
| B. A `where` rule on the type, such as `Image where width == 1024` | No new clause. But a rule is a question about a value, and cannot in general be turned into an order |
| C. Only in the operator's file | Nothing new in AOL. But the same application would make different things on two servers |

**Choice: A.**

- Pictures: `png`, `jpeg` or `webp`, with `width` and `height`. Audio: `wav` or `mp3`, with a longest `length`, and either `voice <name>` for speech or the word `music`. Video: `mp4`, with `width`, `height` and `length`.
- `voice narrator` is a name the application chooses. The operator connects it to a real voice.
- `aos check` refuses a missing or unknown setting, a `makes` clause on any other type, and one of these types inside a record, a list or an application's input. A file is a whole result or a whole parameter, for now.
- `aos check` refuses to hand a file to a step that writes text, because no model reads files yet (AOS-REQ-IMAGE-INPUT). It refuses `accept` on a step that makes a file for the same reason: no judge can see it.
- SVG stays text. It can hold scripts, and a step can already write it.

### 2. Who writes the prompt

| Option | For and against |
|---|---|
| **A. The step's input is the prompt** | One step, one order, one price, known before it starts. A text step before it can write the prompt, and that prompt is a published result that people can read and approve |
| B. A tool that a text model may call | The model can try again by itself. The number of paid orders is then up to the model |
| C. A text model always writes the prompt inside the step | Better prompts for short inputs. A hidden extra call, and the prompt is not a result of its own |

**Choice: A.** B can be added later on the same command.

- For a picture, music or a video, the prompt is the agent's `role` followed by the step's text inputs.
- For speech, only the text input is sent, and the capability has exactly one. The role is never sent, because it could be read aloud.
- An `Image` input is the picture to change, or the first picture of a video. Its bytes are sent inline, as in ADR-0060.

### 3. How a service is connected

A media file names the services, like the tools file and the agents file: `--media <file>`, or `AGENTOS_MEDIA` on a server. The prices below are examples.

```json
{
  "services": {
    "poster-maker": {
      "adapter": "google",
      "model": "gemini-nano-banana-3",
      "apiKeyEnv": "GOOGLE_API_KEY",
      "makes": "image",
      "formats": ["png"],
      "sizes": ["1024x1024"],
      "price": { "usd": 0.04, "per": "file" }
    },
    "speaker": {
      "adapter": "google",
      "model": "gemini-3.8-flash-tts",
      "apiKeyEnv": "GOOGLE_API_KEY",
      "makes": "speech",
      "formats": ["wav"],
      "maxCharacters": 5000,
      "maxSeconds": 600,
      "voices": { "narrator": "Kore" },
      "price": { "usd": 0.001, "per": "second" }
    }
  }
}
```

- **The port** is `IMediaGateway` in `AgentOS.Gateways`, with three calls: send an order, ask for a job, cancel a job. Sending answers with either the file or a job id. An adapter turns these into one service's requests. A media call made anywhere else is a review finding.
- **At deployment**, each step that makes a file needs a service that can make exactly what it declares, with every voice it names. If none can, the deployment is refused and says what is missing.
- **When several can**, the cheapest for that order is taken, and the choice is recorded.
- **There is no change of service after a refusal.** Sending a refused prompt on to the next service would look for the one with the weakest rules.
- The file holds no key. Addresses must be `https`, or `http` on this machine. A finished file is fetched only from hosts the adapter names, and the key is not sent to any other host.
- **Recorded services.** `"adapter": "recorded"` answers with files from a folder. `aos test` accepts no other adapter, so a test can never pay.

### 4. The order

A new command, `OrderMedia`, under a new action key, `media.generate`. AOL writes it `generate`: `allow generate`, `deny generate`, `require approval generate by role producer within 2h`.

| Option | For and against |
|---|---|
| **A. A command and a verb of its own** | An author sees in the source which agent may spend money on media. Nothing is allowed by default |
| B. The existing `call` | No new word. But every agent that may ask a text model could then order videos |
| C. An ordinary tool call | A tool returns one text at once, and has no price |

**Choice: A.**

- The command holds the work item, the service, the settings, the full prompt and the hashes of the pictures it sends. What is approved, stored and sent is one text, as in ADR-0064.
- The price is not in the command. Admission takes it from the deployment's catalog, so a runtime cannot understate it (ADR-0055).
- Only the runtime issues it, for the agent that works on the open step. There is one open order for each step.
- A second command, `RecordMediaOrder`, records how the order goes on. Only the host sends it.
- `OrderMedia` can wait for approval as it is. The approver sees the prompt, the settings, the pictures and the highest price.
- Events say that a file was ordered, made, refused or cut off. They hold the prompt's hash and not its text, because events are read more widely.

### 5. What it costs

| `per` | The highest price | Settled at |
|---|---|---|
| `file` | The price | The price |
| `second`, for video | The price × the declared `length`, which the service is told | The price × the length of the file |
| `second`, for sound | The price × `maxSeconds`, the longest sound the service can return | The price × the length of the file |
| `1000 characters` | The price × the characters sent, rounded up | The same |

A service cannot be told exactly how long speech or music becomes, so the declared `length` is no safe limit for its price. That is why sound uses `maxSeconds`, which the media file must give with a price per second. A sound that is longer than declared is paid for and not published.

**A price in tokens.**

| Option | For and against |
|---|---|
| **A. The operator turns it into one of the three units, for the declared size and quality** | Simple, and visible in one file. A wrong number makes the limit wrong |
| B. Each adapter knows each service's token formula | Nothing to work out. But formulas change with each model, and an old one is wrong without anyone noticing |

**Choice: A.** The operator guide gets a worked example. Usage that a service reports, in tokens or money, is recorded beside our own figure, so an operator can compare the two. A reported price in money replaces our figure.

- An order also counts as one model call for a `modelCalls` limit. It takes nothing from a `tokens` limit.
- An application with a `money` limit cannot use a service without a price. The deployment is refused.
- An application that makes files and has no `money` limit gets a warning from `aos check`.
- When a service says it did not accept the order at all (a wrong key, an unknown model, too many requests), the reservation is freed. After any other failure it stays counted.

### 6. Where files are kept

A port, `IFileStore`, with two implementations:

| Store | Used by |
|---|---|
| A folder | `aos run` and `aos test`, and a server on a single machine (question 1) |
| S3-compatible storage | Servers, and always when there is more than one host |

- A file's name in the store is the tenant and the SHA-256 of its bytes. The same file is kept once for each tenant, and never shared between tenants. A shared file would let one tenant find out what another has.
- A new file is written under a temporary name while it is hashed, and gets its name only when it is complete. On S3 a conditional write keeps two hosts from writing the same name.
- The largest size is enforced while the file arrives, not after. The operator can change it. Without a setting it is 20 MB for a picture, 50 MB for sound and 200 MB for video (question 4).
- Keys for the store come from the environment, or from the platform's own identity on AWS.
- An S3 client is a new package. `AWSSDK.S3` is Apache-2.0, which ADR-0061 allows. The owner approves it in the pull request that adds it.
- MinIO is not used in our server setup or tests: [its repository was archived on 2026-04-25](https://github.com/minio/minio) and gets no more fixes. The build item chooses a maintained S3 server for tests.
- Runtime §15.1 asks for encryption with a key for each tenant. This decision does not deliver it. Until it is built, the operator switches on encryption of the disk or bucket, and the guide says so.

### 7. What is published

| Option | For and against |
|---|---|
| **A. A small JSON record in `content`, marked `format: file`** | The kernel's rules for versions, hashes and inputs stay as they are. The mark `format` exists since ADR-0065 |
| B. New columns for the file, and an empty `content` | Every reader of `content` must learn about a second kind of result |

**Choice: A.** The record always has its fields in this order:

```json
{"file":"<sha-256>","type":"image/png","bytes":183204,"width":1024,"height":1024,
 "ai":{"service":"poster-maker","model":"gemini-nano-banana-3","at":"2026-12-31T12:00:00Z"}}
```

- The artifact's own hash covers the record, and the record holds the file's hash. A later step that pins the version therefore pins the file.
- `ai` says that the file was made by AI, by which service and model, when, and with which voice. The time is the journaled one, so a resumed run writes the same record.
- The kernel publishes such a record only when a finished order of the same work item names the same file. Nobody can publish a file that was not ordered.
- Database and events hold the record and never the bytes.

**The check before publishing.** The runtime reads the file's structure itself: the format, width, height and length, against `makes`. A video or sound may differ from the declared length by half a second, and sound may always be shorter. It does not decode the content, because a decoder for untrusted pictures is a common way into a server. So a file with the right structure and damaged content can pass. Our tests decode every recorded file with an independent program.

A file that does not fit is not published, its price stays counted, and the step fails. It is not ordered again by itself.

### 8. Reading a file

- `GET /v1/executions/{id}/files/{workItem}/{version}`, for callers who may read the run. The right is checked first, so a caller without it gets the same answer whether or not the file exists.
- The file is read and its hash compared before the first byte is sent. If they differ, the caller gets an error with the reason and no file.
- It is always sent as a download, with its exact type, and may not be stored by shared caches. A browser therefore never runs it as a page.
- The SDK gets one method for it. `aos run` gets `--files <folder>` and prints the path of each file it made.

### 9. Sending once, and following a job

| State | Meaning | What a host does that finds it |
|---|---|---|
| `Ordered` | Admitted and paid for in the budget, not sent | Records `Sending`, then sends |
| `Sending` | Sent, with no answer recorded | Looks for a saved file of this order. If there is one, uses it. If not, records `Unknown` |
| `Making` | The service gave a job id | Asks for that job, on durable timers as in ADR-0055 |
| `Finished` | The file is stored and checked | Publishes |
| `Failed` | Refused, failed, or past its time limit | The step fails with the reason |
| `Unknown` | The service may or may not have received it | See below. The price stays counted |

- **An answer is saved before it is recorded.** The host stores the file, then a small note under the order's own name, and only then records `Finished`. If it stops between these moves, the next host finds the note and does not pay again.
- **`Unknown`, for a picture or sound:** ordered once more by itself (question 5), if the budget has room for a second full price. If that is also cut off, the step fails.
- **`Unknown`, for a video:** the second order is an ordinary `OrderMedia` command that admission always parks for a person, whatever the rules say. Approved, it is sent. Refused or not answered in time, the step fails. This also gives a person the decision that `Held` lacks today. The same can be done for outside agents later.
- The person's role comes from the rule. An agent that makes videos therefore writes `allow generate by role producer`, as `ask` already does. `aos check` refuses a video step without a role, and the deployment is refused when nobody has it.
- **Videos need a service that gives a job id** before the video is ready. A service that only answers with the finished video cannot be used, because a restart could not continue it. Google's background mode must be confirmed first.
- A service that does recognise a repeated order can be marked `recognisesRepeats`. It is then sent the same order again, and nothing becomes `Unknown`.
- **Time limit:** `timeLimitMinutes` in the media file, 5 for pictures and sound and 30 for video by default. When it passes, the job is cancelled if the service can do that, and the step fails.
- **A finished job whose file cannot be copied** is copied again until the time limit, without a new order.
- **A cancelled run:** the host cancels open jobs where it can. Nothing is published, and the price stays counted.

### 10. Marks for media made by AI

- Every file is published with the `ai` part of its record, and API, SDK and `aos run` show it.
- The bytes are never changed. A mark that the service put in stays.
- The media file says for each service whether it marks its files: `"marks": "SynthID"`, or nothing. The deployment warns about a service without one.
- AgentOS does not write a mark of its own into files in the first version (question 6).

[Article 50 of the EU AI Act](https://artificialintelligenceact.eu/article/50/) asks providers of such systems to mark their output so that machines can detect it, and those who use them to say so when they publish deep fakes. The page gives 2 August 2026 as the date of application. Which duty falls on AgentOS and which on its customers is a question for a lawyer, before this is sold in the EU. OpenAI also requires that listeners are told a voice is made by AI. The guide says both.

### 11. What the first version refuses

- **Copied voices.** Only voices from the operator's list are sent, and no adapter has a call that makes a voice from a recording. The guide tells operators to list only the service's prebuilt voices, because AgentOS cannot always tell which kind an id is.
- **Changing photos and videos of real people.** Only a picture made by AI in the same run can be sent to a service. When people can start an application with a picture (AOS-REQ-START-WITH-IMAGE), that picture still cannot be changed until the owner decides otherwise.
- AgentOS cannot recognise a real person in a prompt or a picture. It relies on the services' rules for that, and does not promise more.

### 12. How long files are kept

- The operator sets `keepDays`; without it, 30 days (question 3). The clean-up deletes the files of runs that ended longer ago, when no newer run of the tenant uses the same file. It also deletes unfinished files and files that no result names, after a day.
- The record of the run stays, with hash, size and type. A download then answers that the file was deleted, and when. A resumed step that needs the file fails with the same reason.
- A bucket that keeps old versions still holds deleted files. The guide says how to set it up.
- **Backup:** a database backup no longer holds everything. The order is: stop the clean-up, back up the database, then copy the files. The copy then has at least every file that the database names.

## How each criterion is met

| Requirement | Criterion | Points |
|---|---|---|
| FILE-RESULTS | AC-1 Bytes match the hash | 6, 8 |
| | AC-2 No bytes in database or events | 7 |
| | AC-3 Too large or of another type is refused | 6, 7 |
| | AC-4 No reading without the right | 8 |
| | AC-5 Deleted after the period, record stays | 12 |
| | AC-6 A later step gets the same file | 7, 12 |
| GENERATE-IMAGE | AC-1 Declared format and size | 1, 7 |
| | AC-2 Changing an earlier picture, both kept | 2: two steps, so two results |
| | AC-3, AC-4 Budget and refusal | 5, 9 |
| | AC-5, AC-6 Marks, and no paid call in tests | 3, 7, 10 |
| GENERATE-AUDIO | AC-1, AC-4 Speech and music | 1, 2, 7 |
| | AC-2 Text that is too long is not sent | 3: `maxCharacters` |
| | AC-3 Only listed voices | 3, 11 |
| | AC-5 to AC-8 Budget, refusal, marks, tests | 3, 5, 7, 9, 10 |
| GENERATE-VIDEO | AC-1 Declared length and size | 1, 7 |
| | AC-2, AC-3 Same job after a restart, time limit | 9 |
| | AC-4 Copied before it is published | 6, 9 |
| | AC-5 A person agrees before a second order | 9 |
| | AC-6 to AC-9 Budget, refusal, marks, tests | 3, 5, 7, 9, 10 |

## Threats

| Threat | Answer |
|---|---|
| A document makes an earlier step write a harmful prompt | The prompt is a published result, and `require approval generate` shows it to a person. Without that rule, only the service's own filter stands in the way |
| A file is built to attack the program that opens it | We read only its structure, with bounds, and never decode it. It is always sent as a download |
| A service's answer links to an address inside our network | Files are fetched only from hosts the adapter names, over `https`, and never through a redirect to another host |
| A very large answer fills memory or disk | The limit is enforced while the file arrives |
| Someone replaces a stored file | The hash is compared before every use |
| One tenant guesses another's file by its hash | Files are kept apart by tenant, and there is no address that takes a hash |
| Prompts and pictures reach an outside company | True, and intended. The operator chooses the service, and the guide says what is sent |
| A media call is repeated and paid twice | Point 9. For pictures and sound this can happen once, and it is counted |

## Build items

| Order | Item | Risk | Needs |
|---|---|---|---|
| 1 | File results: both stores, the record, the download, `--files`, the clean-up, the backup guide. Tried with recorded files, so nothing is paid | High | AOS-W-TYPED-RESULTS-IN-RUNS merged (the `format` mark) |
| 2 | Pictures: the types and `makes`, `generate`, `OrderMedia`, prices, the port, the recorded adapter, the Google adapter, and then the OpenAI one (question 2) | High | 1 |
| 3 | Speech and music | High | 2 |
| 4 | Video: jobs, the time limit, and a person's decision on a second order | High | 2, and the durable wake-up after an approval from AOS-W-APPROVE-TOOL-CALL, which is on hold |

`require approval generate` also needs that wake-up. Until it is built, a deployment with such a rule is refused, so it never looks like a protection that is not there.

## Not included

- Reading pictures, sound or video with a model, and judging how good they are.
- A person looking at a file before it is published. They can refuse the prompt before, or discard the file after.
- Files inside records or lists, and several files from one step.
- Files as an application's input (AOS-REQ-START-WITH-IMAGE). It can use the store and the record of points 6 and 7.
- Deleting the files of one run on request. The operator's period is the only way for now.
- Live voice, long films, joining clips.

## Consequences

- Good: when a service closes, the operator changes a file. The application does not change.
- Good: every paid order has a known highest price before it is sent.
- Bad: a server has a second store, with its own backup, rights and clean-up.
- Bad: prices are kept by hand. A price that is too low makes the money limit wrong, and we cannot detect it unless the service reports what it charged.
- Bad: services offer more settings than `makes` does. Quality belongs to the service's entry in the media file.
- Bad: only structure is checked. A strange or ugly picture is published.

## Questions decided

The owner accepted the recommendation on all six on 2026-12-31.

| # | Question | Answer |
|---|---|---|
| 1 | May a server on a single machine keep files in a folder? | Yes. It would otherwise need a second server program only for files. S3-compatible storage stays required for more than one host. This changes the first approved text, which asked for it on every server |
| 2 | Which services come first? | Google, because one account covers pictures, speech, music and video. Then OpenAI for pictures, which proves that a second adapter needs no other change |
| 3 | How long are files kept if the operator sets nothing? | 30 days after the run ends. Files can hold personal data, so keeping them for ever should be a choice |
| 4 | How large may a file be if the operator sets nothing? | 20 MB for a picture, 50 MB for sound, 200 MB for video |
| 5 | May a picture or sound be ordered a second time without a person when an order was cut off? | Yes, once. It costs little, and both prices are counted |
| 6 | Does AgentOS write a mark of its own into each file in the first version? | No. The record says it, and some services add their own marks. This is decided again when a lawyer has answered the question in point 10 |

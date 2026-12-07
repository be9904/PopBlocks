# Scenario files: block input without the board

Three recorded-style scenarios so the Unity side can be built and tested without the ESP32 board,
Wi-Fi or Python. Each scenario: 10 blocks are placed one by one, then a **prompt** arrives
(for example "cozy warm book popup"), then the user rearranges blocks.

| File | Name | Prompt |
|---|---|---|
| `Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt` | Cozy reading village | cozy warm book popup |
| `Assets/BlockBoardScenarios/scenario2_spooky_forest_popup.txt` | Spooky moonlit forest | spooky moonlit forest popup |
| `Assets/BlockBoardScenarios/scenario3_summer_seaside_popup.txt` | Summer seaside | bright summer seaside popup |

## How to play a scenario

**A. Inside Unity, no network (recommended for now)**

1. On the `BlockBoard` object (with `BlockBoardReceiver`), turn **Use Network** off.
2. Add `BlockBoardReplay` to the same object and drag a scenario file into **Scenario**.
3. Press Play. `BlockPlaced`, `BlockRemoved`, `UnknownBlock` and `PromptReceived` fire exactly as with the real board.
   - Keys: Space = pause / resume, N = next message now, Backspace = restart. `Speed` = 2 plays twice as fast; `Loop` repeats.
   - Shortcut: menu **PopBlocks → Open Offline Demo Scene** builds a desktop scene with all of this set up (scenario 1, on loop).
   - `test_coordinates_check.txt` (same format, no prompt) places blocks on the four corners and walks along row 1 and column 1,
     to check that R1C1 is front-left, C1 → C4 runs +X and R1 → R6 runs +Z (away from the user).

**B. Over UDP, like the real board (Use Network on)**

```
python python/tools/replay_board.py Assets/BlockBoardScenarios/scenario1_cozy_book_popup.txt
python python/tools/replay_board.py <file> --speed 2 --loop
```

Works on one PC without Wi-Fi (127.0.0.1). The tool prints each step as it plays.

## File format

- JSON Lines: one JSON object per line. Lines starting with `#` are comments (they describe each step).
- First JSON line: `{"type":"scenario","name":...,"prompt":...}` (header; not sent to the receiver).
- Then the same messages the board sends: `hello`, `state`, `place`, `remove`, `unknown` (see PROTOCOL.md),
  plus one `prompt` line:

```json
{"type":"prompt","text":"cozy warm book popup","source":"user","seq":22,"ms":18000}
```

- `ms` is the time since the start of the scenario. The players rewrite `seq` and `ms` when sending,
  so pausing, looping and re-sending never look like duplicates.
- A `state` follows every change, like the real firmware. The players also re-send the current state every second.
- To make your own scenario, copy a file and edit it by hand, or keep the same line format.

## The prompt message

`prompt` is **not sent by the board**. In the real system it will come from the UI or the AI side
(the Python AI model). In the scenarios it marks the moment the user asks for a style.
In Unity: `receiver.PromptReceived += text => ...`. What happens next (calling the AI model,
changing the look of the scene) is still open.

## Example meanings of block ids (placeholder)

The team has not decided what each block means. The scenarios use this example so the scenes make sense:

| id | R1k | R2k2 | R3k3 | R4k7 | R10k | R22k | R47k | R100k |
|---|---|---|---|---|---|---|---|---|
| example object | house | tree | lamp | bookshelf | character | path | water | rock |

## What the scenarios cover

| Case | Where |
|---|---|
| 10 placements in a row | all three |
| prompt event | all three |
| move = remove, then place elsewhere | all three |
| lift a block (remove only) | 1, 3 |
| add a block after the prompt | 1, 2 |
| unknown block (`?`) placed and removed | 2 |
| fast swap: only `place` arrives for an occupied cell | 3 |
| quick lift and put back | 3 |

## The three scenarios

### Cozy reading village  (`scenario1_cozy_book_popup.txt`)

- Prompt: **"cozy warm book popup"**  ·  length about 36 s  ·  41 messages

Board after phase 1 (10 blocks placed):

```
          C1        C2        C3        C4
   R6  R100k     .         .         .         
   R5  .         .         R47k      .         
   R4  .         R4k7      .         R2k2      
   R3  R2k2      R1k       .         .         
   R2  .         R22k      R3k3      .         
   R1  .         R22k      .         R10k      
   (R1 = nearest the user)
```

Changes after the prompt:

- move R2C3 → R3C3: lamp moved next to the house
- lift R5C3: pond lifted off the board
- lift R6C1: rock lifted ...
- put R2k2 on R6C1: ... and a tree put in its place
- move R1C4 → R4C3: character walks to the house
- put R4k7 on R5C2: second bookshelf added

Final board:

```
          C1        C2        C3        C4
   R6  R2k2      .         .         .         
   R5  .         R4k7      .         .         
   R4  .         R4k7      R10k      R2k2      
   R3  R2k2      R1k       R3k3      .         
   R2  .         R22k      .         .         
   R1  .         R22k      .         .         
   (R1 = nearest the user)
```

### Spooky moonlit forest  (`scenario2_spooky_forest_popup.txt`)

- Prompt: **"spooky moonlit forest popup"**  ·  length about 38 s  ·  43 messages

Board after phase 1 (10 blocks placed):

```
          C1        C2        C3        C4
   R6  .         R100k     .         .         
   R5  .         .         R1k       .         
   R4  R2k2      .         R47k      .         
   R3  .         R22k      .         R2k2      
   R2  R22k      .         R2k2      .         
   R1  R22k      .         R10k      .         
   (R1 = nearest the user)
```

Changes after the prompt:

- unknown block on R2C2 (1700 mV): a block that is not in the table yet (id ?)
- lift R2C2: unknown block lifted again
- put R2k2 on R5C1: extra tree
- put R2k2 on R6C4: extra tree
- move R1C3 → R4C2: character walks into the forest
- put R3k3 on R5C2: lantern next to the cabin
- move R4C3 → R6C3: pond moved to the back

Final board:

```
          C1        C2        C3        C4
   R6  .         R100k     R47k      R2k2      
   R5  R2k2      R3k3      R1k       .         
   R4  R2k2      R10k      .         .         
   R3  .         R22k      .         R2k2      
   R2  R22k      .         R2k2      .         
   R1  R22k      .         .         .         
   (R1 = nearest the user)
```

### Summer seaside  (`scenario3_summer_seaside_popup.txt`)

- Prompt: **"bright summer seaside popup"**  ·  length about 36 s  ·  43 messages

Board after phase 1 (10 blocks placed):

```
          C1        C2        C3        C4
   R6  R47k      R47k      R47k      .         
   R5  .         R100k     .         .         
   R4  .         .         .         R10k      
   R3  .         R2k2      .         .         
   R2  R1k       .         .         R1k       
   R1  .         R22k      R22k      .         
   (R1 = nearest the user)
```

Changes after the prompt:

- swap R2C4 → R3k3: fast swap house -> lamp: the board may report only 'place' (no 'remove')
- put R47k on R6C4: sea extended
- move R3C2 → R4C1: tree moved
- lift R4C4 and put it back: character lifted and put back quickly
- move R4C4 → R5C3: character walks to the beach
- lift R5C2: rock removed

Final board:

```
          C1        C2        C3        C4
   R6  R47k      R47k      R47k      R47k      
   R5  .         .         R10k      .         
   R4  R2k2      .         .         .         
   R3  .         .         .         .         
   R2  R1k       .         .         R3k3      
   R1  .         R22k      R22k      .         
   (R1 = nearest the user)
```


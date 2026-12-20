---
name: sts2-mcp-player
description: Play or validate Slay the Spire 2 through the local sts2-ai-agent MCP tools, including access to live game metadata from the Mod API (cards/relics/monsters/etc.) for richer decision-making. Use when navigating the main menu, timeline, map, combat, rewards, shops, rest sites, events, chests, card selections, potions, or debug-enabled test flows, and when another agent needs a strict state-first workflow that avoids stale indexes, invalid room actions, and tool-profile confusion.
---

# STS2 MCP Player

Use this skill when driving the STS2 MCP mod as a gameplay agent or when validating the live MCP contract against the running game.

## Connection

Use the STS2 tools already exposed by the host. Before external play, use `health_check` to check
the connection and whether in-game auto-play owns the character. For local-first server names and
optional host configuration, see [references/remote-connection.md](references/remote-connection.md).

## Two ways to play

Mode A: you act. Start with `decide` when you do not already have fresh state; use a current action or
wait state for the next decision. A single combat `act` can carry a `then` plan when its schema
offers it. Follow the shared contract below and respect host limits on autonomous loops.

Mode B: the mod acts, you plan. Start/pause the mod through the local `POST /session/control` endpoint and use `get_planner_briefing` / `update_play_strategy` for strategic guidance. Do not issue competing direct actions while mod auto-play owns the character.

The in-game overlay agent loads the shared play contract below plus the `screen-playbooks.md` and `strategy.md` sections for the screen it is on as its system prompt. Follow those same documents. Do not invent a parallel workflow.

<!-- BEGIN SHARED PLAY CONTRACT -->

## Core Play Rules

1. **Act from the latest state.** Choose only from `available_actions` with a concise one-sentence `reason`. Never invent indexes or actions; take card, target, node, reward and selection indexes from the latest payload.
2. **Route by `state.session`.** `mode` is `singleplayer` or `multiplayer`; `phase` is `menu`, `character_select`, `multiplayer_lobby` or `run`. Control only the local player and never assume teammate control.
3. **Resolve overlays first.** `MODAL`, `CARD_SELECTION`, reward-card overlays, inspect overlays, and timeline/unlock overlays take priority over room flow; `modal.underlying_screen` names the room underneath.
4. **Plan only known combat steps.** When `act` offers `then`, combat may include up to nine follow-ups; name hand cards by `card_cid`. Stop before an unknown draw or choice. Each follow-up checks fresh state and stops on divergence, pending, refusal, or unknown outcome.
5. **Wait when settling or blocked.** Treat `UNKNOWN` as transient once; if it persists, stop guessing. When `combat.action_readiness.can_use_combat_actions` is `false`, read `reason`: `modal_open` means clear the modal first; `hand_in_card_play`, `action_queue_unsettled`, `game_action_running`, `not_player_action_phase`, `snapshot_stabilizing`, or `combat_paused` mean wait with `wait_until_actionable`. Treat `pending` as an instruction to wait or resolve the newly exposed choice—never blindly resend the prior action.
6. **Never treat `proceed` as a universal fallback.** On `MULTIPLAYER_LOBBY`, use `available_actions` (`host_multiplayer_lobby`, `join_multiplayer_lobby`, `select_character`, `ready_multiplayer_lobby`, `unready`, `disconnect_multiplayer_lobby`); re-picking a character requires unreadying first.

## Game Data & Failure Rules

- **Use known facts first.** Read payload descriptions, `glossary`, and metadata already known this run. Query `get_game_data_item`, `get_game_data_items`, or `get_relevant_game_data` (omit `item_ids` to derive current-screen ids) only for a missing decision-critical mechanic.
- **Live state overrides metadata.** Live state controls legality, targeting, and current damage; metadata explains static mechanics only.
- **Handle errors by `error.code`.** `invalid_request`, `invalid_action`, and `invalid_target` require corrected arguments from fresh state, never the same call again. `outcome_unknown` means the action may have executed—never automatically replay it; decide from fresh state. Retry only when `error.retryable` is `true` after checking fresh state.

For per-screen action sequences and strategy rules, follow the playbook and strategy section for the current screen (in-game: injected automatically; external MCP: read [references/screen-playbooks.md](references/screen-playbooks.md) and [references/strategy.md](references/strategy.md)).

<!-- END SHARED PLAY CONTRACT -->

## External MCP Session & Recovery Rules

- **Decision snapshots:** `decide` returns `state`, action descriptors (`available_actions`), and `scene_guidance` from one frame on current mods (the sidecar falls back to separate reads on older mods). A screen change alone needs no state read; fetch guidance only if needed.
- **Reuse returned state:** Use `act`'s `state`, or a current `final_state` after a `then` plan, for the next decision. Check `plan.stop_reason` and every `plan.steps[].status` first (even if the first action completed: a sidecar can report `rejected` while a step has `outcome_unknown`). If either indicates an unknown outcome, `final_state` may predate that step—get fresh state before deciding and never replay it.
- **Wait & settle:** For transitions or `pending` needing settlement, use `wait_until_actionable` and its returned `state`; check `actionable`.
- **Context deduplication:** Session deduplication marks unchanged deck, relic descriptions, ascension effects, glossary, and decision guidance with `*_unchanged` / `glossary_delta`; changes are sent again. If context compaction lost unchanged static blocks, call `get_game_state(full_state=true)` to restore them.
- **Error details:** `error.status_code` mirrors the API status when present; `internal_error` is unexpected, not retryable. Game-data tools return `collection_not_found` (fix the name), `game_data_unavailable` (check `retryable`), or `invalid_game_data` (do not retry). On `outcome_unknown`, inspect `reconciliation.state` (which does not prove the action's effect) before deciding from fresh state.

## Reading a Decision

Both MCP surfaces expose the same tool face, and the read half of a decision can be one call:

- When fresh state is missing, stale or lost, call `decide`. For a needed field absent from compact
  state, call `get_raw_game_state`; after context compaction, use `get_game_state(full_state=true)`
  to restore lost unchanged static blocks.
- `decide` answers with `state` (the compact `agent_view`, same shape as `get_game_state`),
  `available_actions` (the descriptors from `get_available_actions`, with their `requires_index` /
  `requires_target` / target hints), and `scene_guidance` (the same object `get_scene_guidance`
  returns). On current mods `decide` reads one snapshot, so the actions belong to the state beside
  them rather than to a frame the game may already have left. The sidecar falls back to separate
  reads for older mods without that snapshot route.
- `scene_guidance` always carries `screen`, `scene`, `guidance`, and `playbook`. `guidance` is empty
  on a screen with no strategic choice; `playbook` is the per-screen action sequence and is never
  empty (an unmapped screen gets the index of the sections). The Python sidecar adds `event_id` /
  `event_options` / `guidance_source` from the offline event index, which the mod does not ship.

## Reading an Action Result

- When `act` returns a current state, on both surfaces `state` is the compact `agent_view`: the same
  shape `get_game_state` returns. Check `status` and `stable` before using it as the next decision's
  input. `action`, `status`, `stable`, and `message` are unchanged.
- For a non-empty `then` plan, inspect `plan.stop_reason` and every `plan.steps[].status` before
  using a present, current `final_state`; earlier completed steps remain completed if the plan stops.
  A sidecar may report `rejected` while a step says `outcome_unknown`. If either indicates an unknown
  outcome, `final_state` may predate it; obtain fresh state before choosing again. An empty `then` uses
  the ordinary single-action response.
- `raw_state=true` returns the full `/state` payload instead. Use it only to inspect a field the
  compact view does not carry: it is roughly 4,000-9,500 tokens per action.
- A rejected index is correctable rather than merely refused. The error object carries
  `error.details.field` (the index you got wrong), `error.details.submitted` (what you sent),
  `error.details.valid_indices` (the indexes the payload accepts right now), and
  `error.details.valid_field` (the payload path they came from: `combat.hand`, `map.options`,
  `combat.hand[].targets`, ...). Fix the call from those instead of resending the same value.
- An action that is not in `available_actions` answers with the code `invalid_action` and the current
  `available_actions` list in its details.
- `status: "outcome_unknown"` means the action request may have completed but its response was lost.
  One `/state` reconciliation was attempted and the state it read is under `reconciliation.state`
  (compact, marked); `reconciliation.state_read` / `action_effect_compared` (always `false`) /
  `action_outcome` (always `"unknown"`) say that the state was read but the action was never compared
  against it, and `succeeded` / `status` describe that read rather than the action. **Never replay the
  action automatically**: if `reconciliation.state_read` succeeded and the state is still fresh, use
  it to decide again; otherwise obtain fresh state first.
- `wait_until_actionable` answers with the same compact `state` as `get_game_state`, so a wait across an
  animation costs a decision-sized payload rather than the full one. `raw_state=true` is its escape
  hatch, exactly as on `act`.

## Run Decision Logs

- Create one markdown log per played or continued run under `agent_knowledge/run_logs/`.
- Use `YYYYMMDD-HHMM_<character>_<seed>.md` when possible; use `unknown-character` or `unknown-seed` until the state exposes the missing value.
- Record route choices, card/relic/potion rewards, shop buys/removes, event branches, rest choices, key combat turns, potion use, lethal planning, and MCP/action anomalies.
- Keep entries short so logging does not block play. If needed, execute the legal action first and flush the note after the returned state stabilizes.
- Use the template in `agent_knowledge/run_logs/README.md` for the header and decision table.

## Choose the Right Tool Surface

- Use the guided profile for normal play and most evaluations.
- Keep `get_relevant_game_data` / `get_game_data_item` / `get_game_data_items` available in guided runs for card, monster, potion, shop, and event decisions.
- The Python sidecar also provides `wait_for_event` for event monitoring; ordinary actionability
  waits use `wait_until_actionable`.
- Prefer `decide` when a step needs state and guidance together; it is the same answers as the individual read tools, from one call.
- Use legacy per-action tools only when a harness explicitly needs tool-by-tool coverage.
- Use `run_console_command` and `inject_event_churn` only in development flows where debug actions are enabled.
- Check who is playing before you act. `health_check` reports `play_running`: when it is `true`, the
  in-game auto-play loop owns the turns, and the mod does not stop an external `act` from racing it.
  Either ask the player to pause auto-play first, or do not act at all and steer it as the planner
  (see "Planning for the In-Game Loop" below).

Both MCP surfaces (the mod's native `/mcp` and this Python sidecar) expose the same tool names and
arguments. `get_scene_guidance` and `decide.scene_guidance` answer the same four keys on both:
`screen`, `scene`, `guidance` (empty where the screen has no strategic choice) and `playbook` (never
empty). The sidecar adds `event_id` / `event_options` / `guidance_source` from the offline index in
`docs/game-knowledge/events.md`, which the mod does not ship.

## Planning for the In-Game Loop

In dual-layer mode the in-game loop splits the work: the fast Jev execution model picks each concrete
action, and an LLM planner only sets the standing strategy Jev follows. The mod runs its own planner,
and an external agent can take that role through two tools instead of playing moves itself.

- Read first: `get_planner_briefing` answers the current `strategy`, whether `dual_layer` is on for this
  instance and `jev_configured`, the `run_summary` and `screen`, up to five `recent_jev_decisions`
  of this run, and a `confidence_trend`. A strategy only matters when `dual_layer` and
  `jev_configured` are both true.
- Write with `update_play_strategy`. Every field is optional and **an omitted field keeps its current
  value**, so a posture nudge does not erase the plan:
  - `goal`: one sentence naming the macro objective for this screen or act ("kill the weakest enemy
    before it buffs", "hold potions for the elite"). It leads every Jev choice. Capped at 400 characters.
  - `posture`: `aggressive`, `defensive`, or `balanced`.
  - `instructions`: one or two sentences of standing guidance.
  - `option_hints`: nudges keyed by **action kind** -- `play_card`, `end_turn`, `use_potion`,
    `choose_map_node`, `choose_reward_card`, ... The mod re-keys them onto the options the current
    frame actually offers (`play_card:0->1`). A key naming a card, target, or index is dropped, because
    indexes change every frame. A map you send replaces the previous map whole.
- `plan_screen` / `plan_round` in the strategy are read-only provenance from the in-game planner (which
  screen and combat round a plan was written for). Rewriting `goal`, `instructions`, or `option_hints`
  clears them; your strategy then applies until you or the in-game planner write again.
- Refresh on evidence, not on a timer: a new act, a new kind of encounter, or a `confidence_trend`
  that is low or `falling`. Repeated `end_turn` rows with distinct turns are normal play, not a stuck
  loop; judge them against the hand and energy in the state, not against the count.
- Do not `act` while planning for a running loop (see "Choose the Right Tool Surface").

For validation flows, read [references/debug-and-validation.md](references/debug-and-validation.md).

For the choices the shared contract does not make for you — which node to enter, when to heal instead of smith, what to buy, when to drink a potion, which enemy to kill first, and how a host and a teammate divide the work — read [references/strategy.md](references/strategy.md). Every rule there names the payload field it reads. Read the file whole; the in-game loop does not, and cannot, because it has no file access — the mod injects one section of it per screen instead (see the note at the top of that file).


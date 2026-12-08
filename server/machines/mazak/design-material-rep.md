# How Mazak represents material

## Parts, fixtures and pallets

A **Mazak part** defines one or more processes. Each process specifies its program, eligible
machines, fixture and `FixQuantity`, the number of pieces handled together. A **fixture** holds that
whole set. Mazak counts pieces but moves the set as a unit. Insight can track each piece by material
ID and serial.

A **Mazak pallet record** associates a fixture with a pallet number. A fixture can be eligible on
several pallets, and a pallet can have several eligible fixtures. By default, a pallet carries one
fixture at a time. A **fixture group** allows fixtures in the same group to occupy a pallet
together. The pallet records describe permitted configurations. The controller's current pallet
assignments describe what is mounted now.

## What a schedule counts

A schedule selects one native part and gives it a due date and a planned quantity. Its quantities
are in **pieces**, including when a fixture holds three or more pieces.

| Field                                | Meaning                                                                                                                                                                                   |
| ------------------------------------ | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `PlanQuantity`                       | Execution ceiling for the schedule. Operators can raise it and continue using the same schedule after it reaches the previous plan.                                                       |
| `CompleteQuantity`                   | Pieces Mazak counts as having completed the schedule's last native process.                                                                                                               |
| `ProcessMaterialQuantity` (Material) | Pieces ready to be loaded for that native process.                                                                                                                                        |
| `ProcessExecuteQuantity`             | Pieces assigned to pallets for that process.                                                                                                                                              |
| `ProcessBadQuantity` (Bad)           | An operator-entered count for tracking. Insight records quality and invalidation in its manufacturing history. Some stock queue and decrement calculations also read this native counter. |

The Mazak UI and Open Database Kit enforce the same deletion rules. Deleting a schedule requires
zero ready material at **every** process and zero executing material, with all pallet assignments
for that schedule cleared. Mazak maintains agreement between executing quantities and pallet
assignments. An idle schedule can be deleted with planned and completed quantities unequal. Deleting
a part requires removing every schedule that references it. A backend can keep an idle schedule
installed for as long as its job might use it.

## FMS Insight schedules

The Mazak GUI allows operators to create multiple schedules that reference the same native part. FMS
Insight creates a distinct native part for each schedule it downloads, giving those schedules a
one-to-one relationship with their parts.

In a **combined schedule**, the Mazak part contains the job's processes. Unloading one process makes
its pieces ready in the Material field of the next process. This suits work whose next process can
begin immediately.

In **split schedules**, each FMS process gets its own native part and schedule at download. For
example, FMS process 2 runs as **Mazak process 1** on its own schedule. Each process requires an
explicit fixture and positive subgroup in the job. Each row starts with zero ready material. An
integration can follow the pieces through a queue or basket and set Material when they become
available to the owning cell. Without an input queue, a later split process needs a resolver to
identify the pieces delivered by the handoff. The translator matches the CSV's full native part name
to the live schedule and reads its comment to identify the job and FMS process.
[Schedule construction](sync/BuildMazakSchedules.cs) · [Log translation](sync/LogTranslation.cs)

## Material tracking model

A completed load station visit sets the boundary between pallet cycles. Insight assumes every piece
that arrived on the pallet participates in an unload, including pieces transferred directly to
another process. The loads establish the next cycle's assignments. Subgroups distinguish positions
within that shared cycle, so Insight can reconstruct the whole pallet from its current cycle.

The face identifies the same physical subgroup in load, machining and unload records. Split
schedules use the installed fixture subgroup. Combined schedules keep the native process as the face
for compatibility. When both schedule types share a pallet, their face numbers must distinguish the
subgroups. When upgrading from earlier split face numbering, drain those pallets and let the old
service process their final CSVs before switching.

The filename is the unit of ingestion progress. Once Insight records a file's event, it can
acknowledge that file and all earlier filenames. This assumes one event per file and publication in
filename order. Mazak publishes the face CSVs at visit completion, and individual files can become
visible at slightly different times.

By default, a later event closes the trailing visit. Mazak prioritizes clearing the load station, so
an idle cart usually starts moving the pallet within a few seconds. When the cart is busy, its next
dropoff can close the visit even if it involves another pallet. The optional quiet interval lets a
completed batch settle during idle time. Choose it to cover the delays observed in batch publication
at that station.

Physical activity and credited job production are separate measurements. When Mazak confirms the
route and quantity, Insight can track the pieces under unidentified IDs. They consume machine time
and require quarantine. The integration owns that routing, including through intermediate baskets.

| Measurement                    | What it represents                                                                     |
| ------------------------------ | -------------------------------------------------------------------------------------- |
| Native Mazak completion counts | Controller schedule execution. Mazak's `ActiveJob.Completed` can include these counts. |
| Completed Parts                | Logged unload activity for pieces with material IDs, including unidentified pieces.    |
| `GetJobProductionSummary`      | Credited job production. Unidentified IDs are excluded for their lifetime.             |

Integrations can compare `GetJobProductionSummary` with planned demand to determine remaining work.

## FMS Insight owns forward progress

Mazak reports what physically happened. The resolver supplies evidence about identities and
transfers, and Insight decides what to record. Where an external system owns identity, ordinary
selection can consume unrelated queued material and attach machining history to the wrong serial.
Waiting for integration support can interrupt production. Insight records a discrepancy when it
cannot safely account for a visit and continues ingesting later CSVs.

Discrepancies are durable audit records. Current-status alarms project the uncertainty that still
affects pallet assignments. A known-subgroup alarm stays active until a later recorded load
establishes its assignment. An unknown-subgroup discrepancy applies to observed or requested
subgroups. An empty pallet can therefore have no current alarm while its audit record remains.
Insight can record an unload without identities when the same visit establishes a verified
replacement on that subgroup.

The integration owns its evidence sources and reports unavailable evidence as a resolution failure
so ingestion can continue. If Insight's own repository cannot record a visit or its discrepancy,
Insight stops the pass and retries from the committed CSV watermark, including after restart. The
watermark keeps committed visits from being replayed. Legacy material selection commits preparation
separately, so a retry can leave unused IDs, serial allocations, or preparatory assignments.

## Schedule quantity and rework

A split process-2 schedule with `FixQuantity = 3` reaches six planned and six complete after two
sets. If one set's process-2 result is invalidated, the backend can raise the plan to nine when it
sees the set waiting for rework. When that set is physically available, it can offer three pieces on
the same schedule. After the rerun Mazak has counted nine pieces through process 2. The job still
calls for six distinct pieces and has six valid process-2 completions.

Raising the plan supplies capacity. Changing Material admits work. Canceling a preparation can leave
unused capacity on the row. Which material to admit and when to retire the row are decisions for the
synchronization loop that controls it.
[Stock Mazak synchronization policy](design-quantity-ownership.md)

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

## What one load station visit reports

Insight assumes a completed Mazak load station visit unloads all material that arrived on the
pallet. Subgroups distinguish the transfers within that visit. For example, a pallet arriving with
three pieces on fixture A and two on fixture B produces two unload-end records, with quantities
three and two, even if a serial is unknown.

Each end CSV supplies the full native part name, native process, `FixedQuantity`, pallet and
station. The installed part-process definition supplies the fixture. For split schedules, Insight
records the fixture subgroup as the face. Combined schedules retain the native process as the face
for compatibility. Insight associates serials using its queue and pallet history or an integration's
exact load/unload resolver. When upgrading from earlier split face numbering, drain those pallets
and let the old service process their final CSVs before switching.

CSV progress assumes one controller event per file and unique filenames in publication order. Mazak
publishes the face CSVs together at visit completion, but the files do not necessarily become
visible at the same instant. By default, a trailing group waits for a later event. Mazak prioritizes
clearing the load station, so when the cart is idle a move-start event usually follows within a few
seconds, even if the pallet is headed to a holding stand. When the cart is busy, its next dropoff
event can close the group even if it involves another pallet. A backend with knowledge of the
controller's batch publication timing can configure a quiet interval to establish that a visit is
complete without waiting for a subsequent controller event.

When Mazak confirms a load's route and quantity but the source identities are unknown, Insight can
still track the physical pieces through subsequent manufacturing operations. These unidentified
pieces require quarantine. The integration owns their physical routing, including through
intermediate baskets. `GetJobProductionSummary` excludes their IDs from production credit for their
lifetime. Mazak's `ActiveJob.Completed` can include controller counts, and Completed Parts counts
logged unloads with material IDs, including unidentified pieces.

## FMS Insight owns forward progress

Mazak reports what physically happened. The resolver adds evidence about identities and transfers,
and Insight decides what to record and continues ingesting later CSVs.

When Insight cannot safely account for a transfer, it records a discrepancy and continues ingestion.
A later verified visit can reestablish tracking. An unknown-face discrepancy alarms while an
observed or requested subgroup is unresolved. The audit record survives an empty pallet.

If the repository cannot record a visit or its discrepancy, Insight stops that reconciliation pass.
The next poll retries from the committed CSV watermark, including after an Insight restart. Legacy
material selection can commit preparatory assignments or serial allocation before the visit is
recorded.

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

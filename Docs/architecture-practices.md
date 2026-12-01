# Architecture Practices

## Goals

This is a solo-developed Unity + FishNet project built for **fast prototyping**, **simple debugging**, and **full human understanding** of how the code works (including when reviewing AI-assisted changes). Every practice below serves those three goals.

---

## 1. Fat classes for gameplay nouns

**What:** Each core gameplay object (`NetworkPlayer`, `Pawn`, `Weapon`, `Projectile`, `Chest`, `Pickup`, etc.) lives in a single class that owns both its data and its behavior. See `Docs/Gameplay Model.drawio`.

**Why:**
- There is always one obvious place to look when reading, changing, or debugging an object's behavior.
- Fewer `NetworkBehaviour` components per prefab avoids FishNet layout mismatches, component-order races, and broken prefab references.
- Changes stay local to 1–2 familiar files instead of sprawling across thin wrapper layers.

## 2. Pure algorithmic cores

**What:** Self-contained math, simulation, and generation logic (`Arena.Movement.Core`, `Arena.LevelGen.Core`, `SiteScorer`/`SitePicker`) is pulled out of `MonoBehaviour`/`NetworkBehaviour` classes into plain C# structs and static functions.

**Why:**
- Keeps the fat gameplay classes readable as high-level coordinators of Unity/FishNet state.
- Makes the trickiest logic fast to test outside Unity (`dotnet test Tools/LevelGenTests`) with zero scene or networking setup.

## 3. Configurable behavior

**What:** Define variant behaviors on gameplay objects through Inspector fields, enums, feature toggles, and prefab variants (`Chest.Kind`, `Pickup.Kind`, `Weapon.FireMode`, `MovementConfig`) rather than subclass hierarchies, interchangeable strategy/interface classes, or checks against global state.

**Why:**
- Avoids inheritance trees, wrapper layers, and polymorphic indirection that hide control flow across many files.
- Keeps all variants of a gameplay noun in one readable place (reinforcing the fat-class model), with conditional `CustomEditor`s (e.g., `PickupEditor`) hiding unused fields.
- Lets you prototype new variants or remix mechanics directly in prefabs without writing new classes or editing code.
- Makes it easy for objects to change behavior dynamically at runtime simply by modifying their configuration.
- Keeps gameplay objects self-contained and decoupled from external managers or singletons.

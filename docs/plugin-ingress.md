# CoD4x plugin ingress identity

The `cod4x-plugin` APIM product contains only the CoD4x ingress API. Dedicated
subscriptions must use the actual subscription resource ID
`cod4x-server-{gameServerId:D}`, with a nonempty lowercase canonical Portal GUID.
The display name is not an identity. The Agent creates these subscriptions and
rotates their keys on explicit plugin install, reinstall, or update.

The API-level policy uses **authenticated `context.Subscription.Id`**, never a
client-supplied server header, as the binding. Each operation inherits that policy
before any Service Bus or HTTP forwarding. Every event in every batch must have a
nonempty D-format `serverId` matching the bound server; rules evaluate, outcomes,
and poll use `gameServerId`. All nested `serverId`/`gameServerId` values must also
match the envelope. Duplicate property names, including escaped names and case
aliases that could confuse serializers, are rejected from the original JSON text.
Events and evaluate requests require `gameType: "CallOfDuty4x"`; nested game types
cannot broaden that scope; the spelling must match the canonical case-sensitive
processor enum name. Existing DTOs, queues, playtime observation validation,
broker IDs, and backend rules validation remain unchanged.

Rules execution claims are made internally by the processor, not exposed as a
plugin APIM operation. Backend execution, action correlation, and connection
identity checks remain necessary for outcomes and polling; server binding does not
replace them. Missing or malformed identity values return 400; valid identities
outside the authenticated server/game scope return 403. An invalid member rejects
the entire batch before forwarding.

`GET /ingest/active-bans` accepts only `gameType=CallOfDuty4x` (or its existing
numeric enum value `24`) and optional nonnegative `skipEntries` and positive
`takeEntries`. The backend request fixes `gameType=CallOfDuty4x`,
`filter=ActiveBans`, and `order=CreatedDesc`; only pagination is forwarded.
Missing, repeated, malformed, or additional query parameters are rejected.
These bans are game-wide, not per-server bans, preserving the shared CoD4x ban
cache. Subscription authentication is still required.

## Credential receipt v2

The optional plugin config `credentialRotationId` and request header
`X-Portal-Credential-Rotation-Id` carry the same nonempty lowercase D-format UUID
for the current Agent operation. The plugin also sends a fresh per-request
cryptographically random 16-byte, nonempty lowercase D-format UUID in
`X-Portal-Credential-Nonce`. These fields are correlation, **not authorization**.
Both headers must be present together, each exactly once and canonical; otherwise
the gateway returns 400. When neither is present, ordinary event success retains
an empty body and no credential proof.

Only a validated dedicated subscription with both valid headers receives
this JSON body on event HTTP 202, after Service Bus accepts the entire batch:

```json
{
  "credentialReceipt": {
    "protocolVersion": 2,
    "gameServerId": "11111111-1111-1111-1111-111111111111",
    "subscriptionId": "cod4x-server-11111111-1111-1111-1111-111111111111",
    "rotationId": "22222222-2222-2222-2222-222222222222",
    "nonce": "33333333-3333-3333-3333-333333333333",
    "receiptMac": "<64 lowercase hexadecimal characters>"
  }
}
```

`gameServerId` and `subscriptionId` are derived from the authenticated subscription.
`receiptMac` is lowercase HMAC-SHA256 hex, keyed with the UTF-8 **matched
`context.Subscription.Key`**. The UTF-8 input is the literal
`portal-cod4x-credential-receipt:v2`, followed by the canonical `gameServerId`,
`subscriptionId`, `rotationId`, and `nonce` in that order, separated by LF
characters with no trailing LF. It never uses a client-supplied key or MAC.
Neither raw keys nor receipts are explicitly logged by the policy. The gateway
emits a receipt only after broker acceptance, not downstream processing.
The APIM expression documentation lists `context.Subscription.Key` but does not
specify its primary/secondary selection semantics. A development gateway test
confirmed that requests using each initial key slot produced a MAC matching the
authenticated key, not the other slot. This does not establish post-rotation
behavior; the local expression harness cannot establish gateway runtime behavior.

The plugin validates and holds this receipt in memory for its loaded configuration
and exposes it as present through RCON health. The Agent verifies the server,
subscription and operation rotation UUID and recomputes the MAC with the freshly
rotated key using constant-time comparison. The plugin checks that the nonce
matches its request. The MAC and nonce prevent outsiders from substituting or
replaying a receipt for a different request; they are **not gateway-exclusive
attestation**, because the plugin holds the same key and can forge a receipt. A
200/202 status, subscription ID alone, key-slot name, or an Agent-authored gateway
probe cannot prove that the loaded plugin used the fresh credential. Plugin/Agent
receipt support must ship together; older plugins continue without proof.

## Migration and deployment ordering

`cod4x_allow_legacy_subscription` defaults to false and is disabled in production
after the legitimate server's dedicated-credential migration. If a temporary
migration exception is explicitly enabled, it accepts **only**
`cod4x_plugin_api.legacy_subscription_id`, exported by the `portal-environments`
remote state. There is no fallback for other subscriptions,
the built-in master subscription, or unknown IDs. The shared subscription still
requires valid server/game identities but cannot bind one server and never
receives a credential receipt.

Deploy the new portal-environments output before planning this Terraform root.
Deploy gateway enforcement with the temporary exception before enabling Agent
dedicated-credential provisioning and user-controlled plugin installation. Verify
the loaded plugin's current-operation receipt with the Agent. Only after migration
is confirmed should the exception be disabled and the shared subscription retired
in its owning environment stack. This repository does not rotate or disable that
subscription, install plugins, or modify game servers for validation. Disabling
the gateway exception rejects the shared credential on every CoD4x ingress
operation without deleting or rotating the subscription resource.

Executable policy tests compile the deployed C# expressions as C# 7 and exercise
binding, malformed batches, query scope, migration, paired-header validation,
authenticated-key MAC and nonce binding, and the Service Bus acceptance branch. Terraform
validation does not substitute for gateway runtime verification during deployment.

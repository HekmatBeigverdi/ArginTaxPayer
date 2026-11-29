import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { createRequire } from "node:module";
import { loadTsx } from "./helpers/load-tsx.mjs";
const React = createRequire(import.meta.url)("react");
const cs = p => readFileSync(new URL("../../../"+p,import.meta.url),"utf8");
const ts = p => readFileSync(new URL("../"+p,import.meta.url),"utf8");

test("reviewed key claim requires an unconsumed 24h approval tied to prior revision",()=>{
  const journal=cs("src/ArginTaxPayer.Infrastructure/Persistence/Signing/EfSigningGenerationJournal.cs");
  assert.match(journal,/\(r\.Kind == 2 \|\| r\.Kind == 3\) && r\.State == 2 && r\.ExpiresAtUtc > now/);
  assert.match(journal,/r\.CurrentKeyVersionId == prior\.Id/);
  assert.match(journal,/r\.ExpectedKeyRevision == prior\.Revision/);
  assert.match(journal,/r\.ConsumedAtUtc == null/);
  assert.match(journal,/VersionNumber = \(prior\?\.VersionNumber \?\? 0\) \+ 1/);
});

test("key finalization consumes approval and selects new key in the same journal transaction",()=>{
  const journal=cs("src/ArginTaxPayer.Infrastructure/Persistence/Signing/EfSigningGenerationJournal.cs");
  assert.match(journal,/approval\.State = 4/);
  assert.match(journal,/approval\.ConsumedByOperationRecordId = op\.Id/);
  assert.match(journal,/previous\.LifecycleState = 3/);
  assert.match(journal,/selection\.KeyVersionId = key\.Id/);
  assert.match(journal,/db\.SigningKeySelections\.Add/);
  assert.match(journal,/SubjectKind = 3/);
  assert.match(journal,/SubjectId = id\.FiscalMemoryId/);
  assert.match(journal,/change_approval_consumed/);
  assert.doesNotMatch(journal,/DbSigningKeyEnvelopes\.Remove/);
});

test("same public key can restore custody and replacing a different key uses plan permissions",()=>{
  const existing=ts("app/taxpayers/existing-key-import.tsx");
  const generation=ts("app/taxpayers/signing-key-generation.tsx");
  assert.match(existing,/state\.replacementApproved/);
  assert.match(existing,/state\.canReplaceWithoutReview/);
  const journal=cs("src/ArginTaxPayer.Infrastructure/Persistence/Signing/EfSigningImportJournal.cs");
  const service=cs("src/ArginTaxPayer.Infrastructure/Signing/Import/SigningKeyImportService.cs");
  assert.match(journal,/FindSameKeyTargetAsync/);
  assert.match(service,/FindSameKeyTargetAsync/);
  assert.match(service,/custody\.StageAsync\(sameKeyTarget\.Identity, key, ct\)/);
  assert.match(generation,/state\.hasKey && !replacementAllowed/);
  assert.match(generation,/state\.freshLogin/);
  assert.match(existing,/state\.freshLogin/);
});


test("a freshly signed-in owner can re-upload a registered quantity-plan key", () => {
  for (const permissions of [
    { canManagePrivateKey: true, freshLogin: true, enabled: true },
    { canManagePrivateKey: true, freshLogin: false, enabled: false },
    { canManagePrivateKey: false, freshLogin: true, enabled: false }
  ]) {
    let index = 0;
    const { default: ExistingKeyImport } = loadTsx(
      new URL("../app/taxpayers/existing-key-import.tsx", import.meta.url), {
        modules: { react: {
          ...React, useEffect: () => {}, useCallback: fn => fn, useRef: () => ({ current: null }),
          useState: initial => {
            const hook = index++;
            return [hook === 1 ? {
              ...permissions, canReplaceWithoutReview: permissions.canManagePrivateKey,
              configured: true, storageReady: true, hasKey: true, lifecycleState: 2
            } : initial, () => {}];
          }
        } }
      });
    const tree = ExistingKeyImport({
      taxpayerId: "taxpayer", memories: [{ id: "registered", memoryIdentifier: "SECOND" }],
      loadingMemories: false, hideMemorySelector: true, allowExistingKeyEntry: true
    });
    const walk = node => !node || typeof node !== "object" ? [] :
      [node, ...React.Children.toArray(node.props?.children).flatMap(walk)];
    const upload = walk(tree).find(node => node.type === "input" && node.props.type === "file");
    assert.ok(upload);
    assert.equal(upload.props.disabled, !permissions.enabled);
  }
});

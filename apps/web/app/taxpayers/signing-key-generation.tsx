"use client";

import { useEffect, useRef, useState } from "react";
import OperationMessageBox from "./operation-message-box";
import SearchableSelect from "../components/searchable-select";

type Memory = { id: string; memoryIdentifier: string; status: number };
type State = { canManagePrivateKey: boolean; canReplaceWithoutReview: boolean; replacementReviewAvailable: boolean; storageReady: boolean; configured: boolean; generationConfigured: boolean; freshLogin: boolean; operationId: string | null; hasKey: boolean; replacementApproved: boolean; fingerprintSha256: string | null };

export default function SigningKeyGeneration({ taxpayerId, memories, loadingMemories, hideMemorySelector = false, onCompleted }:
  { taxpayerId: string; memories: Memory[]; loadingMemories: boolean; hideMemorySelector?: boolean; onCompleted?: () => void }) {
  const [selected, setSelected] = useState("");
  const memory = memories.find(item => item.id === selected) ?? memories[0];
  const memoryId = memory?.id ?? "";
  const [state, setState] = useState<State | null>(null);
  const [consent, setConsent] = useState(false);
  const [busy, setBusy] = useState(false);
  const [loadingState, setLoadingState] = useState(true);
  const [error, setError] = useState("");
  const [notice, setNotice] = useState("");
  const operation = useRef("");
  const [refreshVersion, setRefreshVersion] = useState(0);

  useEffect(() => {
    if (!memoryId) return;
    let active = true;
    setState(null); setError(""); setNotice(""); setConsent(false); setLoadingState(true);
    void fetch(`/api/signing/${taxpayerId}/${memoryId}`, {
      cache: "no-store", credentials: "same-origin"
    }).then(async response => {
      const data = await response.json();
      if (!response.ok) throw new Error(data.error || "وضعیت کلید قابل دریافت نیست.");
      if (active) { setState(data); operation.current = data.generationOperationId || crypto.randomUUID(); }
    }).catch(ex => { if (active) setError(ex instanceof Error ? ex.message : "خطا در دریافت وضعیت کلید."); })
      .finally(() => { if (active) setLoadingState(false); });
    return () => { active = false; };
  }, [taxpayerId, memoryId, refreshVersion]);

  const replacementAllowed = state?.replacementApproved || state?.canReplaceWithoutReview;

  async function generate() {
    if (!memory || busy || !state?.canManagePrivateKey || !state.storageReady || !state?.generationConfigured || !state.freshLogin || !consent || !memoryId ||
      state.hasKey && !replacementAllowed) return;
    setBusy(true); setError(""); setNotice("");
    try {
      const response = await fetch(`/api/signing/${taxpayerId}/${memoryId}/generate`, {
        method: "POST", cache: "no-store", credentials: "same-origin",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ operationId: operation.current || crypto.randomUUID(), consentVersion: "server-custody-v1", acceptServerCustody: true }),
        signal: AbortSignal.timeout(35000)
      });
      const type = response.headers.get("content-type") || "";
      if (!response.ok) {
        const data = await response.json().catch(() => null);
        const explanations: Record<string, string> = {
          custody_unavailable: "نگهداری امن کلید در دسترس نیست.",
          reauthentication_required: "برای ساخت کلید مجدداً وارد حساب شوید.",
          unauthorized: "نشست ورود معتبر نیست.",
          forbidden: "دسترسی ساخت کلید فقط برای مالک مؤدی مجاز است.",
          key_change_requires_review: "برای این حافظه قبلاً کلید ثبت شده است؛ تعویض به تأیید نیاز دارد.",
          recovery_required: "نتیجه عملیات نامشخص است؛ پیش از اقدام مجدد وضعیت کلید را بازخوانی کنید."
        };
        throw new Error(explanations[data?.error] || "ساخت کلید انجام نشد؛ کد خطا: " + (data?.error || response.status));
      }
      if (type.toLowerCase().startsWith("application/zip")) {
        const blob = await response.blob();
        const url = URL.createObjectURL(blob);
        const link = document.createElement("a");
        link.href = url;
        link.download = /^[A-Za-z0-9]{1,64}$/.test(memory.memoryIdentifier)
          ? `signing-keys-${memory.memoryIdentifier}.zip`
          : "signing-keys.zip";
        document.body.appendChild(link);
        link.click();
        link.remove();
        window.setTimeout(() => URL.revokeObjectURL(url), 60000);
        onCompleted?.();
        setNotice(`کلیدها دانلود شدند. اثر انگشت: ${response.headers.get("x-signing-key-fingerprint") || "نامشخص"}`);
      } else {
        const data = await response.json();
        setNotice(data.status === "replayed"
          ? "این عملیات قبلاً انجام شده و کلید خصوصی دوباره قابل دانلود نیست؛ برای دریافت بسته جدید عملیات تازه‌ای آغاز کنید."
          : "عملیات انجام شد، اما تحویل اولیه کلید خصوصی در این پاسخ موجود نیست.");
      }
    } catch (ex) {
      setError(ex instanceof Error && (ex.name === "TimeoutError" || ex.name === "AbortError")
        ? "زمان پاسخ ساخت کلید به پایان رسید. پیش از تلاش مجدد، وضعیت کلید را بازخوانی کنید تا کلید تکراری ساخته نشود."
        : ex instanceof Error ? ex.message : "خطا در تولید کلید.");
    }
    finally { setBusy(false); }
  }

  if (loadingMemories) return <p className="field-hint">در حال دریافت حافظه مالیاتی…</p>;
  if (!memoryId) return <p className="field-hint">ابتدا کد حافظه مالیاتی را ثبت کنید.</p>;
  return <div className="signing-key-generation" aria-busy={busy}>
    <button type="button" className="identity-secondary" disabled={busy || loadingState}
      onClick={() => setRefreshVersion(value => value + 1)}>بازخوانی مجوز و وضعیت ساخت</button>
    {!hideMemorySelector && <label>حافظه مالیاتی
      <SearchableSelect id="signing-key-memory" value={memoryId} disabled={busy}
        options={memories.map(item=>({value:item.id,label:item.memoryIdentifier}))}
        placeholder="جست‌وجوی حافظه مالیاتی…" onChange={setSelected} />
    </label>}
    {error && <OperationMessageBox key={error} kind="error" title="عملیات ناموفق بود">{error}</OperationMessageBox>}
    {notice && <OperationMessageBox key={notice} kind="success" title="عملیات انجام شد">{notice}</OperationMessageBox>}
    {state?.fingerprintSha256 && <p className="field-hint">اثر انگشت کلید عمومی فعلی: <bdi dir="ltr">{state.fingerprintSha256}</bdi></p>}
    {state?.hasKey && !replacementAllowed && <OperationMessageBox kind="info" title="کلید فعال موجود است">
      {state.replacementReviewAvailable ? "برای ساخت کلید جایگزین، درخواست تأیید مدیر سطح ۱ را ثبت کنید."
        : "برای ساخت کلید جایگزین، اشتراک فعال لازم است."}
    </OperationMessageBox>}
    {state?.replacementApproved && <OperationMessageBox kind="warning" title="جایگزینی کلید تأیید شده است">
      مجوز یک‌بارمصرف فعال است؛ ایجاد کلید جدید نسخه قبلی را حذف نمی‌کند. پس از ثبت Public Key جدید، اتصال را دوباره آزمایش کنید.
    </OperationMessageBox>}
    {state?.generationConfigured && !state.storageReady && <p role="alert" className="party-error">جدول نگهداری رمزگذاری‌شده کلید در دیتابیس تست آماده نیست؛ وضعیت Migration گام ۲۲ را بررسی کنید.</p>}
    {loadingState && <p role="status" className="field-hint">در حال بررسی تنظیمات ساخت کلید…</p>}
    {!loadingState && state && !state.generationConfigured &&
      <p role="status" className="field-hint">ساخت کلید در API آماده نیست. حالت Database، کلید اصلی رمزگذاری و Migration نگهداری کلید را بررسی کنید.</p>}
    {state && (!state.canManagePrivateKey
      ? <p role="status" className="field-hint">ساخت کلید با حساب مالک مؤدی انجام می‌شود.</p>
      : !state.freshLogin && <p className="field-hint">برای تولید کلید دوباره احراز هویت کنید.</p>)}
    <label className="signing-custody-consent"><input type="checkbox" checked={consent} disabled={busy}
      onChange={event => setConsent(event.target.checked)} />رضایت می‌دهم کلید جدید تولید و نسخه اولیه خصوصی آن فقط یک‌بار دانلود شود.</label>
    <button type="button" className="identity-primary" disabled={loadingState || busy || !state?.canManagePrivateKey || !state.storageReady || !state?.generationConfigured || !state.freshLogin || !consent || (state.hasKey && !replacementAllowed)}
      onClick={() => void generate()}>{busy ? "در حال تولید و آماده‌سازی دانلود…" : "ساخت و دانلود کلید جدید"}</button>
    <p className="field-hint">کلید عمومی را در کارپوشه بارگذاری کنید؛ کد حافظه مالیاتی پس از ثبت توسط سامانه مالیات ارائه می‌شود. کلید خصوصی را فقط در نرم‌افزار مالی امن خود وارد کنید.</p>
  </div>;
}

"use client";
import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react';
import OperationMessageBox from "./operation-message-box";
import SearchableSelect from "../components/searchable-select";
import { createStoredZip } from "../../lib/stored-zip.mjs";

type Memory = { id: string; memoryIdentifier: string; status: number };
type State = { storageReady: boolean; configured: boolean; freshLogin: boolean; operationId: string | null;
  canManagePrivateKey: boolean; canReplaceWithoutReview: boolean; replacementReviewAvailable: boolean;
  hasKey: boolean; recoveryAvailable: boolean; replacementApproved: boolean; fingerprintSha256: string | null; lifecycleState: number | null };
function message(code: string, status: number) {
  if (code === 'reauthentication_required') return 'برای ورود کلید، دوباره وارد حساب شوید و ظرف پنج دقیقه اقدام کنید.';
  if (status === 401) return 'نشست ورود منقضی شده است؛ دوباره وارد شوید.';
  if (status === 403) return 'ورود کلید فقط با حساب مالک مؤدی مجاز است؛ دسترسی مدیریتی کافی نیست.';
  if (code === 'invalid_key_or_public_mismatch') return 'کلید یا رمز آن معتبر نیست، قالب پشتیبانی نمی‌شود، یا کلید عمومی با کلید خصوصی تطابق ندارد.';
  if (code === 'key_change_requires_review') return 'برای این حافظه کلید ثبت شده است؛ تعویض آن به درخواست و تأیید تغییر نیاز دارد.';
  if (code === 'recovery_required') return 'نتیجه ذخیره قطعی نیست. برای پیگیری همان عملیات، همان کلید را دوباره وارد کنید؛ کلید دیگری جایگزین نکنید.';
  if (status === 413) return 'حجم اطلاعات کلید بیش از حد مجاز است.';
  if (status === 429) return 'تعداد درخواست‌ها زیاد است؛ یک دقیقه بعد تلاش کنید.';
  return 'سرویس نگهداری امن کلید در دسترس نیست یا نتیجه درخواست مشخص نشد. بازخوانی کنید؛ برای پیگیری، همان کلید را دوباره وارد کنید.';
}

export default function ExistingKeyImport({ taxpayerId, memories, loadingMemories, onLoadingChange, hideMemorySelector = false, allowExistingKeyEntry = false, initialPublicKey, onCompleted }:
  { taxpayerId: string; memories: Memory[]; loadingMemories: boolean; onLoadingChange?: (value: boolean) => void; hideMemorySelector?: boolean; allowExistingKeyEntry?: boolean; initialPublicKey?: string; onCompleted?: () => void }) {
  const [selected, setSelected] = useState('');
  const memory = memories.find(m => m.id === selected) ?? memories[0];
  const memoryId = memory?.id ?? '';
  const endpoint = `/api/signing/${taxpayerId}/${memoryId}`;
  const [state, setState] = useState<State | null>(null);
  const [loading, setLoading] = useState(false);
  const [busy, setBusy] = useState(false);
  const [readingFile, setReadingFile] = useState(false);
  const [consent, setConsent] = useState(false);
  const [downloadKeys, setDownloadKeys] = useState(false);
  const [error, setError] = useState('');
  const [notice, setNotice] = useState('');
  const privateKey = useRef<HTMLTextAreaElement>(null);
  const password = useRef<HTMLInputElement>(null);
  const publicKey = useRef<HTMLTextAreaElement>(null);
  const operation = useRef('');
  const sequence = useRef(0);
  const clearSecrets = useCallback(() => {
    if (privateKey.current) privateKey.current.value = '';
    if (password.current) password.current.value = '';
  }, []);
  const reload = useCallback(async () => {
    if (!memoryId) return;
    const current = ++sequence.current;
    setLoading(true); setError(''); onLoadingChange?.(true);
    try {
      const res = await fetch(endpoint, { cache: 'no-store', credentials: 'same-origin', signal: AbortSignal.timeout(15000) });
      const data = await res.json();
      if (!res.ok) throw new Error(message(data.error, res.status));
      if (current !== sequence.current) return;
      setState(data);
      operation.current = data.replacementApproved ?
        (!operation.current || operation.current === data.operationId ? crypto.randomUUID() : operation.current) :
        data.operationId || operation.current || crypto.randomUUID();
    } catch (ex) {
      if (current === sequence.current) { setState(null); setError((ex as Error).message); }
    } finally {
      if (current === sequence.current) { setLoading(false); onLoadingChange?.(false); }
    }
  }, [endpoint, memoryId, onLoadingChange]);
  useEffect(() => {
    setState(null); setNotice(''); setConsent(false); setDownloadKeys(false); operation.current = ''; clearSecrets();
    void reload();
    return () => { sequence.current++; clearSecrets(); };
  }, [reload, clearSecrets]);

  async function recoverPendingImport() {
    if (!state?.recoveryAvailable || !state.canManagePrivateKey || !state.freshLogin || busy || loading) return;
    setBusy(true); setError(""); setNotice("");
    clearSecrets();
    try {
      const res = await fetch(endpoint + "/recover-import", {
        method: "POST", credentials: "same-origin", cache: "no-store",
        signal: AbortSignal.timeout(35000)
      });
      const data = await res.json().catch(() => null);
      if (!res.ok || data?.status !== "recovered") {
        const messages: Record<string, string> = {
          reauthentication_or_scope_required: "برای بازیابی، با حساب مالک مؤدی دوباره وارد شوید.",
          no_pending_import: "عملیات معلق قابل بازیابی یافت نشد؛ وضعیت را بازخوانی کنید.",
          integrity_failure: "اعتبارسنجی کلید ذخیره‌شده ناموفق بود؛ عملیات تغییری نکرد.",
          recovery_required: "عملیات هنوز نیازمند بررسی است؛ رکورد قبلی حذف نشده است.",
          custody_unavailable: "امکان خواندن کلید رمزگذاری‌شده فراهم نیست."
        };
        const stages: Record<string, string> = {
          envelope_format: "ساختار رکورد رمزگذاری‌شده",
          envelope_missing: "یافتن رکورد",
          decrypt: "رمزگشایی با Master Key فعلی",
          pkcs8: "اعتبارسنجی ساختار کلید RSA",
          provider_version: "نسخه Provider",
          journal: "ثبت نهایی عملیات در Journal"
        };
        const stage = typeof data?.stage === "string" ? stages[data.stage] : undefined;
        throw new Error((messages[data?.error] || "بازیابی انجام نشد؛ اطلاعات کلید حفظ شده است.") +
          (stage ? " مرحله ناموفق: " + stage + "." : ""));
      }
      await reload();
      onCompleted?.();
      setNotice("کلید خصوصی رمزگذاری‌شده قبلی با موفقیت بازیابی و ثبت آن نهایی شد. اکنون می‌توانید تست اتصال را اجرا کنید.");
    } catch (ex) {
      setError(ex instanceof Error ? ex.message : "بازیابی ناموفق بود.");
    } finally { setBusy(false); }
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (busy || loading || readingFile || !state?.canManagePrivateKey || !state.configured || !state.freshLogin || !consent) return;
    setBusy(true); setError(''); setNotice('');
    let privatePem = privateKey.current?.value ?? '';
    let payload = JSON.stringify({ operationId: operation.current,
      privateKey: privatePem, password: password.current?.value ?? '',
      publicKey: publicKey.current?.value ?? '', acceptServerCustody: consent });
    clearSecrets();
    try {
      const res = await fetch(endpoint, { method: 'POST', credentials: 'same-origin', cache: 'no-store',
        headers: { 'Content-Type': 'application/json' }, body: payload, signal: AbortSignal.timeout(35000) });
      const data = await res.json();
      if (!res.ok) throw new Error(message(data.error, res.status));
      let downloadNotice = "";
      if (downloadKeys && memory) {
        if (typeof data.publicKeyPem === "string" && /^[A-Za-z0-9]{1,64}$/.test(memory.memoryIdentifier)) {
          try {
            const zip = createStoredZip([["public.key", data.publicKeyPem], ["private.key", privatePem]]);
            const url = URL.createObjectURL(new Blob([zip.buffer], { type: "application/zip" }));
            const link = document.createElement("a");
            link.href = url;
            link.download = `signing-keys-${memory.memoryIdentifier}.zip`;
            link.click();
            window.setTimeout(() => URL.revokeObjectURL(url), 1000);
            downloadNotice = " دانلود بستهٔ کلید آغاز شد.";
          } catch {
            downloadNotice = " دانلود ZIP انجام نشد.";
          }
        } else {
          downloadNotice = " دانلود ZIP انجام نشد.";
        }
      }
      setNotice('کلید با نگهداری رمزگذاری‌شده ثبت شد.' +
        (data.publicKeyCompared ? ' کلید عمومی ارائه‌شده نیز تطابق دارد.' : '') + ' اتصال به سامانه مؤدیان هنوز بررسی نشده است.' + downloadNotice);
      await reload();
      onCompleted?.();
    } catch (ex) {
      setError(ex instanceof Error && ex.name !== 'TimeoutError' ? ex.message : message('', 503));
    } finally { payload = ''; privatePem = ''; clearSecrets(); setBusy(false); }
  }

  if (loadingMemories) return <p className="field-hint">در حال دریافت حافظه مالیاتی…</p>;
  if (!memoryId) return <p className="field-hint">ابتدا کد حافظه مالیاتی را در بخش «حافظه‌های مالیاتی» ثبت کنید.</p>;
  const canImport = state?.canManagePrivateKey === true && state.configured === true && state.storageReady === true && state.freshLogin === true && !state.recoveryAvailable && !busy && !loading;
  const existingKeyReady = state?.hasKey === true && state.lifecycleState === 2 && !state.replacementApproved && !state.canReplaceWithoutReview;
  if (existingKeyReady && !allowExistingKeyEntry) return <div className="existing-key-import" aria-busy={loading || busy}>
    {loading && <p role="status" className="field-hint">در حال دریافت وضعیت کلید…</p>}
    {error && <OperationMessageBox key={error} kind="error" title="وضعیت کلید دریافت نشد">{error}</OperationMessageBox>}
    {notice && <OperationMessageBox key={notice} kind="success" title="عملیات انجام شد">{notice}</OperationMessageBox>}
  </div>;
  return <div className="existing-key-import" aria-busy={loading || busy}>
    <div className="taxpayer-section-heading">
      {!hideMemorySelector && <label>حافظه مالیاتی
        <SearchableSelect id="existing-key-memory" value={memoryId} disabled={busy||loading}
          options={memories.map(m=>({value:m.id,label:m.memoryIdentifier}))}
          placeholder="جست‌وجوی حافظه…" onChange={setSelected} />
      </label>}
      <button type="button" className="identity-secondary" disabled={loading || busy} onClick={() => void reload()}>بازخوانی وضعیت کلید</button>
    </div>
    {loading && <p role="status" className="field-hint">در حال دریافت وضعیت کلید…</p>}
    {error && <OperationMessageBox key={error} kind="error" title="عملیات ناموفق بود">{error}</OperationMessageBox>}
    {notice && <OperationMessageBox key={notice} kind="success" title="عملیات انجام شد">{notice}</OperationMessageBox>}
    {state?.fingerprintSha256 && <p className="field-hint">اثر انگشت کلید عمومی (SHA-256): <bdi dir="ltr">{state.fingerprintSha256}</bdi></p>}
    {state?.replacementApproved && <OperationMessageBox kind="warning"
      title="مجوز جایگزینی کلید فعال است">
      مدیر سطح ۱ جایگزینی کلید را تأیید کرده است. پس از ورود مجدد، می‌توانید کلید جدید را ثبت کنید.
      این مجوز فقط یک‌بار مصرف می‌شود و حداکثر ۲۴ ساعت اعتبار دارد.
    </OperationMessageBox>}
    {state?.recoveryAvailable && <div role="status" className="field-hint">
      کلید خصوصی قبلاً به‌صورت رمزگذاری‌شده ذخیره شده اما ثبت آن نیمه‌تمام است. بدون واردکردن مجدد Private Key، همان عملیات را بازیابی کنید.
      <button type="button" className="identity-secondary" disabled={busy || loading || !state.freshLogin}
        onClick={() => void recoverPendingImport()}>{busy ? "در حال بازیابی…" : "بازیابی و نهایی‌سازی کلید ذخیره‌شده"}</button>
    </div>}
    {state?.hasKey && state.lifecycleState !== 1 && !state.replacementApproved && <OperationMessageBox kind="info"
      title="ورود دوبارهٔ کلید همین حافظه">
      کلید خصوصی متناظر با همین حافظه را وارد کنید. {state.canReplaceWithoutReview
        ? "در طرح تعدادی، کلید متفاوت پس از ثبت جایگزین کلید همین حافظه می‌شود. سپس اتصال را دوباره آزمایش کنید."
        : state.replacementReviewAvailable
          ? "برای ثبت کلید متفاوت، ابتدا درخواست جایگزینی را ثبت کنید."
          : "می‌توانید کلید فعلی همین حافظه را برای بازیابی دوباره وارد کنید."}
    </OperationMessageBox>}
    {state && !loading && <>
      {state.configured && !state.storageReady && <p role="alert" className="party-error">جدول نگهداری رمزگذاری‌شده کلید آماده نیست. Migration گام ۲۲ را روی دیتابیس تست بررسی کنید؛ تا زمان رفع مشکل، کلید خصوصی ارسال نمی‌شود.</p>}
      {!state.configured && <p role="status" className="field-hint">API در حال اجرا قابلیت ورود کلید را غیرفعال گزارش می‌کند. تنظیمات Provider=Database و MasterKey را در API بررسی و سرویس را مجدداً راه‌اندازی کنید. سلامت دیتابیس به معنی فعال‌بودن Vault نیست.</p>}
      {!state.canManagePrivateKey
        ? <p role="status" className="field-hint">ورود کلید خصوصی با حساب مالک مؤدی انجام می‌شود.</p>
        : !state.freshLogin && <p role="status" className="field-hint">برای فعال شدن آپلود، دوباره وارد حساب شوید و ظرف پنج دقیقه به همین حافظه برگردید.</p>}
      <form onSubmit={submit} autoComplete="off">
        {initialPublicKey && <p className="field-hint">فایل کلید خصوصی دانلودشده را انتخاب کنید. کلید عمومی ساخته‌شده برای تطبیق در فرم قرار دارد.</p>}
        <p className="field-hint">فایل کلید خصوصی را انتخاب کنید یا متن آن را وارد کنید. قالب قابل قبول RSA 2048 و PKCS#8 با عنوان PRIVATE KEY یا ENCRYPTED PRIVATE KEY است. برای حافظه‌ای که کلید عمومی دارد، فقط کلید خصوصی متناظر با همان کلید عمومی بدون فرایند جایگزینی پذیرفته می‌شود.</p>
        <label>فایل کلید خصوصی<input type="file" accept=".pem,.txt" disabled={!canImport || readingFile} onChange={async event => {
          const input = event.currentTarget;
          const file = input.files?.[0];
          const target = privateKey.current;
          if (!file || !target) return;
          target.value = "";
          setReadingFile(true);
          setError("");
          try {
            if (file.size > 65536) throw new Error("حجم فایل کلید بیش از حد مجاز است.");
            const pem = await file.text();
            if (privateKey.current === target && input.files?.[0] === file) target.value = pem;
          } catch (ex) {
            if (privateKey.current === target && input.files?.[0] === file)
              setError(ex instanceof Error ? ex.message : "خواندن فایل کلید انجام نشد.");
          } finally {
            if (input.files?.[0] === file) input.value = "";
            setReadingFile(false);
          }
        }}/></label>
        <label>متن کلید خصوصی<textarea ref={privateKey} required maxLength={65536} rows={5} dir="ltr"
          autoComplete="off" spellCheck={false} disabled={!canImport || readingFile} /></label>
        <label>رمز فایل کلید (فقط برای کلید رمزدار)<input ref={password} type="password" maxLength={1024}
          autoComplete="new-password" disabled={!canImport} /></label>
        <label>کلید عمومی برای تطبیق (اختیاری)<textarea ref={publicKey} defaultValue={initialPublicKey} maxLength={16384} rows={3}
          dir="ltr" spellCheck={false} disabled={!canImport} /></label>
        <label className="signing-custody-consent"><input type="checkbox" checked={consent} disabled={!canImport}
          onChange={e => setConsent(e.target.checked)} />اجازه می‌دهم کلید خصوصی به‌صورت رمزگذاری‌شده در سامانه نگهداری شود.</label>
        <label className="signing-custody-consent"><input type="checkbox" checked={downloadKeys} disabled={!canImport}
          onChange={event => setDownloadKeys(event.target.checked)} />پس از ثبت، هر دو کلید همین حافظه را در یک ZIP دانلود کن.</label>
        <button type="submit" className="identity-primary" disabled={!canImport || !consent || readingFile}>
          {busy ? 'در حال ثبت کلید…' : 'ورود کلید موجود'}</button>
      </form>
    </>}
  </div>;
}

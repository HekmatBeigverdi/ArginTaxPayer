"use client";
import { useCallback, useEffect, useRef, useState, type FormEvent } from "react";
import InvoiceParticipantForm from "./invoice-participant-form";
import TaxpayerWorkspace from "../taxpayers/taxpayer-workspace";
import SectionLoading from "../components/section-loading";

type FiscalRow = { id: string; buyerId: string; type: "buyer" | "taxpayer";
  kind: number | null; name: string; identifier: string; status: number };
type BuyerDetails = { id: string; status: number; revision: number; firstName?: string; lastName?: string;
  registeredName?: string; nationalCode?: string; nationalIdentifier?: string;
  registrationNumber?: string | null };
type Taxpayer = { id: string; kind: number; displayName: string; normalizedIdentifier: string;
  status: number; revision: number };
type Mode = "view" | "edit" | "archive" | "restore";
const errorText = (status: number) => status === 403 ? "دسترسی ویرایش این پرونده را ندارید." :
  status === 404 ? "این پرونده در محدوده دسترسی فعلی یافت نشد." :
  status === 409 ? "این پرونده در حال استفاده، تغییرکرده یا وابسته به سوابق دیگر است. مجدداً بارگذاری کنید." :
  "ثبت تغییرات ناموفق بود.";

export default function FiscalRecordModal({ record, isLevel1, onClose, onChanged }:
  { record: FiscalRow; isLevel1: boolean; onClose: () => void; onChanged: () => Promise<void> }) {
  const [person, setPerson] = useState<BuyerDetails | Taxpayer | null>(null);
  const [mode, setMode] = useState<Mode>("view");
  const [name, setName] = useState(""); const [family, setFamily] = useState("");
  const [identifier, setIdentifier] = useState(""); const [registration, setRegistration] = useState("");
  const [buyerKind, setBuyerKind] = useState(record.kind ?? 1);
  const [busy, setBusy] = useState(false); const [loading, setLoading] = useState(true);
  const [fiscalLoading, setFiscalLoading] = useState(true);
  const [error, setError] = useState(""); const [notice, setNotice] = useState("");
  const closeRef = useRef<HTMLButtonElement>(null); const dialog = useRef<HTMLDivElement>(null);
  const status = person?.status ?? record.status;
  const isArchived = status === (record.type === "buyer" ? 2 : 3);
  const changingStatus = mode === "archive" || mode === "restore";
  const statusAction = mode === "archive" ? "بایگانی" : "خروج از بایگانی";
  const title = record.type === "buyer" ? "خریدار" : "مؤدی";
  const buyerPath = "/api/party-workspace/customers/" + record.buyerId + "/parties/" +
    record.id + (record.kind === 1 ? "/natural" : "/legal");
  const source = record.type === "buyer" ? buyerPath : "/api/taxpayers/" + record.id;
  const load = useCallback(async () => {
    setLoading(true); setError(""); setPerson(null);
    try {
      const res = await fetch(source, { credentials: "same-origin", cache: "no-store" });
      if (!res.ok) throw new Error(errorText(res.status));
      const raw = await res.text();
      if (!raw.trim()) throw new Error("سرویس پرونده پاسخ خالی برگرداند؛ API را بررسی کنید.");
      let details: BuyerDetails & Taxpayer;
      try { details = JSON.parse(raw) as BuyerDetails & Taxpayer; }
      catch { throw new Error("پاسخ پرونده JSON معتبر نیست؛ API را بررسی کنید."); }
      if (!details || details.id !== record.id)
        throw new Error("اطلاعات برگشتی با شناسه پرونده انتخاب‌شده مطابقت ندارد.");
      setPerson(details);
      setBuyerKind(record.kind ?? 1);
      setName(record.type === "buyer"
        ? (record.kind === 1 ? details.firstName || "" : details.registeredName || "")
        : details.displayName);
      setFamily(details.lastName || "");
      setIdentifier(details.nationalCode || details.nationalIdentifier || details.normalizedIdentifier || "");
      setRegistration(details.registrationNumber || "");
    } catch (ex) { setError((ex as Error).message); }
    finally { setLoading(false); }
  }, [source, record.type, record.kind]);
  useEffect(() => { void load(); }, [load]);
  useEffect(() => {
    const before = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    closeRef.current?.focus();
    const handle = (event: KeyboardEvent) => {
      if (event.key === "Escape" && !busy) onClose();
      if (event.key === "Tab" && dialog.current) {
        const elements = Array.from(dialog.current.querySelectorAll<HTMLElement>(
          'summary,button:not([disabled]),input:not([disabled]),select:not([disabled]),textarea:not([disabled])')).filter(element => element.getClientRects().length > 0);
        if (!elements.length) return;
        if (event.shiftKey && document.activeElement === elements[0]) {
          event.preventDefault(); elements[elements.length - 1].focus();
        } else if (!event.shiftKey && document.activeElement === elements[elements.length - 1]) {
          event.preventDefault(); elements[0].focus();
        }
      }
    };
    window.addEventListener("keydown", handle);
    return () => { window.removeEventListener("keydown", handle); before?.focus(); };
  }, [busy, onClose]);

  async function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!person || busy) return;
    setBusy(true); setError(""); setNotice("");
    try {
      let res: Response;
      if (changingStatus) {
        const archived = mode === "archive";
        const path = record.type === "buyer"
          ? "/api/party-workspace/customers/" + record.buyerId + "/parties/" + record.id + "/archive-status"
          : "/api/taxpayers/" + record.id + (archived ? "/archive" : "/restore");
        res = await fetch(path, {
          method: record.type === "buyer" ? "PATCH" : "POST", credentials: "same-origin",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(record.type === "buyer"
            ? { expectedRevision: person.revision, archived }
            : { expectedRevision: person.revision })
        });
      } else if (record.type === "buyer") {
        res = await fetch("/api/party-workspace/customers/" + record.buyerId +
          "/parties/" + record.id + "/identity", {
          method: "PUT", credentials: "same-origin",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            kind: buyerKind, identifier, name, lastName: buyerKind === 1 ? family : null,
            registrationNumber: buyerKind === 2 ? registration || null : null,
            expectedRevision: person.revision
          })
        });
      } else {
        const taxpayer = person as Taxpayer;
        let revision = taxpayer.revision;
        if (identifier.trim() !== taxpayer.normalizedIdentifier) {
          res = await fetch("/api/taxpayers/" + record.id + "/legal-identifier", {
            method: "PATCH", credentials: "same-origin",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ identifier, expectedRevision: revision }) });
          if (!res.ok) throw new Error(errorText(res.status));
          revision = (await res.json() as Taxpayer).revision;
        }
        if (name.trim() !== taxpayer.displayName) {
          res = await fetch("/api/taxpayers/" + record.id + "/display-name", {
            method: "PATCH", credentials: "same-origin",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ displayName: name, expectedRevision: revision }) });
        } else {
          res = new Response(null, { status: 200 });
        }
      }
      if (!res.ok) throw new Error(errorText(res.status));
      setMode("view"); setNotice(mode === "archive"
        ? "پرونده بایگانی شد؛ سوابق آن به‌صورت فیزیکی حذف نشده‌اند."
        : mode === "restore" ? "پرونده از بایگانی خارج شد." : "اطلاعات پرونده ویرایش شد.");
      await onChanged();
      onClose();
    } catch (ex) { setError((ex as Error).message); }
    finally { setBusy(false); }
  }
  return <div className="invoice-register__overlay" onMouseDown={e => {
    if (e.target === e.currentTarget && !busy) onClose();
  }}>
    <div className="invoice-register__dialog fiscal-dialog" role="dialog" aria-modal="true"
      aria-label={"پرونده " + title + " — " + record.name} ref={dialog}>
      <header className="invoice-register__dialog-header">
        <div><h2>{changingStatus ? statusAction + " " : mode === "edit" ? "ویرایش " : "مشاهده پرونده "}
          {title} — {record.name}</h2>
          <p>این پرونده مستقل از حساب ورود کاربر نرم‌افزار است.</p></div>
        <button type="button" ref={closeRef} className="identity-secondary"
          disabled={busy} onClick={onClose} aria-label="بستن پنجره" title="بستن">×</button>
      </header>
      <div className="argin-modal-body fiscal-dialog-body">
        <>
          <details name="fiscal-sections" className="fiscal-section" open>
            <summary>اطلاعات هویتی {title}{loading && <SectionLoading />}</summary>
            <div className="fiscal-section-content" aria-busy={loading}>
          {loading ? <p className="field-hint">در حال دریافت اطلاعات هویتی…</p> : !person ?
            <div role="alert"><p>{error}</p><button type="button" className="identity-secondary" onClick={() => void load()}>تلاش مجدد</button></div> : <>
          {mode === "view" && <div className="console-directory-actions">
            {status === 1 && <button type="button" className="identity-primary" onClick={() => setMode("edit")}>ویرایش {title}</button>}
            <button type="button" className="identity-secondary" onClick={() => setMode(isArchived ? "restore" : "archive")}>
              {isArchived ? "خروج از بایگانی" : "بایگانی " + title}
            </button>
            <button type="button" className="identity-secondary" onClick={() => void load()}>بازخوانی پرونده</button>
          </div>}
          {mode === "edit" && record.type === "buyer" && <p className="field-hint">نام، شناسه قانونی و نوع شخصیت قابل ویرایش‌اند. پیش از هر تغییر، نسخه قبلی هویت در تاریخچه مستقل ثبت می‌شود. صورتحساب صادرشده باید Snapshot اختصاصی زمان صدور را نگهداری کند.</p>}
          {mode === "archive" && <p className="invoice-missing">
            این عملیات حذف فیزیکی نیست. شناسه و سوابق پرونده باقی می‌مانند. برای خریدار یا مؤدی دارای صورتحساب،
            تغییر اطلاعات فعلی نباید اطلاعات ثبت‌شده در صورتحساب قبلی را بازنویسی کند.
          </p>}
          {mode === "restore" && <p className="field-hint">{title} پس از تأیید دوباره فعال می‌شود.</p>}
          {mode !== "view" && <form className="invoice-fields" aria-label={changingStatus ? statusAction : undefined} onSubmit={save}>
            {mode === "edit" && <>
            {record.type === "buyer" && <label>نوع شخصیت خریدار
              <select value={buyerKind} onChange={e => { setBuyerKind(Number(e.target.value));
                setIdentifier(""); setName(""); setFamily(""); setRegistration(""); }}>
                <option value={1}>حقیقی</option><option value={2}>حقوقی</option>
              </select>
              <small>با تغییر نوع شخصیت، نام و شناسه معتبر متناسب با نوع جدید وارد کنید.</small>
            </label>}
            {record.type === "taxpayer" && <label>شناسه قانونی مؤدی
              <input dir="ltr" inputMode="numeric" value={identifier}
                onChange={e => setIdentifier(e.target.value)} required maxLength={11}/>
              <small>این شناسه با شماره اقتصادی بخش اطلاعات مالیاتی متفاوت است و فقط قبل از صدور صورتحساب قابل تغییر است.</small>
            </label>}
            <label>{record.type === "buyer" && buyerKind === 1 ? "نام" : "نام / عنوان"}
              <input value={name} onChange={e => setName(e.target.value)} required
                maxLength={256}/></label>
            {record.type === "buyer" && buyerKind === 1 && <label>نام خانوادگی
              <input value={family} onChange={e => setFamily(e.target.value)}
                required maxLength={100}/></label>}
            {record.type === "buyer" && <label>{buyerKind === 1 ? "کد ملی" : "شناسه ملی"}
              <input dir="ltr" value={identifier} onChange={e => setIdentifier(e.target.value)}
                required/></label>}
            {record.type === "buyer" && buyerKind === 2 && <label>شماره ثبت
              <input dir="ltr" value={registration} onChange={e => setRegistration(e.target.value)}/></label>}
            </>}
            <button className="identity-primary" type="submit" disabled={busy}>
              {busy ? "در حال ثبت…" : changingStatus ? "تأیید " + statusAction : "ذخیره ویرایش " + title}
            </button>
            <button type="button" className="identity-secondary" onClick={() => setMode("view")}>انصراف</button>
          </form>}
          {mode === "view" && <>
            <dl className="taxpayer-facts">
              <div><dt>نام / عنوان</dt><dd>{record.name}</dd></div>
              <div><dt>نوع شخصیت</dt><dd>{record.kind === 1 ? "حقیقی" : "حقوقی"}</dd></div>
              <div><dt>شناسه قانونی (اطلاعات هویتی)</dt><dd dir="ltr">{identifier}</dd></div>
              <div><dt>شناسه پرونده</dt><dd dir="ltr">{record.id}</dd></div>
            </dl>
            <p className="field-hint">شماره اقتصادی صورتحساب در بخش «اطلاعات مالیاتی، تماس و نشانی» مدیریت می‌شود و با شناسه قانونی متفاوت است.</p>
          </>}
          </>}
            </div>
          </details>
          {!isArchived && <details name="fiscal-sections" className="fiscal-section">
            <summary>اطلاعات مالیاتی، تماس و نشانی — شماره اقتصادی{fiscalLoading && <SectionLoading />}</summary>
            <div className="fiscal-section-content">
            <InvoiceParticipantForm onLoadingChange={setFiscalLoading} key={record.id} customerId={record.buyerId} subjectId={record.id}
              role={record.type === "buyer" ? "buyer" : "seller"} personKind={record.kind ?? undefined}/>
            </div>
          </details>}
            {!isArchived && record.type === "taxpayer" && <section className="argin-memory-step" aria-label="حافظه مالیاتی و اتصال به سامانه مؤدیان">
              <TaxpayerWorkspace initialTaxpayerId={record.id} customerId={record.buyerId}
                showCreateForm={false} showTaxpayerList={false} isLevel1={isLevel1}/>
            </section>}
        </>
        {person && error && <p role="alert" className="party-error">{error}</p>}
        {notice && <p role="status" className="party-success">{notice}</p>}
      </div>
    </div>
  </div>;
}


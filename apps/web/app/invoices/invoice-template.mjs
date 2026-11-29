// Small deterministic XLSX template without a third-party workbook dependency.
// XLSX is an OOXML ZIP archive. Stored entries ensure browser importer support.
import { createStoredZip } from "../../lib/stored-zip.mjs";
const xmlEscape=value=>String(value).replace(/&/g,"&amp;").replace(/</g,"&lt;").replace(/>/g,"&gt;");
const table=[
 ["description","quantity","unitPrice","discount","vatRate"],
 ["کاغذ A4",2,5000,0,10],["خودکار آبی",5,2000,100,10],
 ["پوشه اداری",3,1500,0,10]
];
function worksheet(data=table){
 const rows=data.map((row,i)=>'<row r="'+(i+1)+'">'+row.map((v,j)=>{
  const ref=String.fromCharCode(65+j)+(i+1);
  return typeof v==="number"?'<c r="'+ref+'"><v>'+v+'</v></c>':
   '<c r="'+ref+'" t="inlineStr"'+(i===0?' s="1"':'')+'><is><t>'+xmlEscape(v)+'</t></is></c>';
 }).join("")+'</row>').join("");
 return '<?xml version="1.0" encoding="UTF-8" standalone="yes"?>'+
 '<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">'+
 '<cols>'+data[0].map((name,i)=>'<col min="'+(i+1)+'" max="'+(i+1)+'" width="'+Math.max(19,Math.min(36,String(name).length+6))+'" customWidth="1"/>').join('')+'</cols>'+
 '<sheetData>'+rows+'</sheetData></worksheet>';
}
export function invoiceTemplateXlsx(data=table){
 return createStoredZip([
  ["[Content_Types].xml",'<?xml version="1.0" encoding="UTF-8"?>'+
   '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'+
   '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'+
   '<Default Extension="xml" ContentType="application/xml"/>'+
   '<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>'+
   '<Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>'+
   '<Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>'+
   '</Types>'],
  ["_rels/.rels",'<?xml version="1.0" encoding="UTF-8"?>'+
   '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'+
   '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>'+
   '</Relationships>'],
  ["xl/workbook.xml",'<?xml version="1.0" encoding="UTF-8"?>'+
   '<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">'+
   '<sheets><sheet name="InvoiceLines" sheetId="1" r:id="rId1"/></sheets></workbook>'],
  ["xl/_rels/workbook.xml.rels",'<?xml version="1.0" encoding="UTF-8"?>'+
   '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'+
   '<Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>'+
   '<Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>'+
   '</Relationships>'],
  ["xl/styles.xml",'<?xml version="1.0" encoding="UTF-8"?>'+
   '<styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">'+
   '<fonts count="2"><font/><font><b/><color rgb="FF173C32"/></font></fonts>'+
   '<fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFE4F2EB"/><bgColor indexed="64"/></patternFill></fill></fills>'+
   '<borders count="1"><border/></borders>'+
   '<cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>'+
   '<cellXfs count="2"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>'+
   '<xf numFmtId="0" fontId="1" fillId="1" borderId="0" xfId="0"/></cellXfs></styleSheet>'],
  ["xl/worksheets/sheet1.xml",worksheet(data)]
 ]);
}

export function bulkInvoiceTemplateXlsx(){
 return invoiceTemplateXlsx([
  ["invoiceKey","taxpayerId","buyerPartyId","issueDateUtc","type","pattern",
   "settlementMethod","cashAmountRial","description","quantity","unitPriceRial",
   "discountPerUnitRial","vatRatePercent"],
  ["INV-001","REPLACE_WITH_TAXPAYER_UUID","REPLACE_WITH_BUYER_UUID",
   "2026-10-20T09:00:00Z",1,1,1,0,"کاغذ A4",2,5000,0,10],
  ["INV-001","REPLACE_WITH_TAXPAYER_UUID","REPLACE_WITH_BUYER_UUID",
   "2026-10-20T09:00:00Z",1,1,1,0,"خودکار آبی",5,2000,100,10],
  ["INV-002","REPLACE_WITH_TAXPAYER_UUID","REPLACE_WITH_BUYER_UUID",
   "2026-10-20T10:00:00Z",1,1,2,0,"خدمات نصب",1,200000,0,10]
 ]);
}

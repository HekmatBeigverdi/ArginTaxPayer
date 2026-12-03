import test from "node:test";
import assert from "node:assert/strict";
import {invoicePreview} from "../app/invoices/invoice-financial-preview.mjs";
const line=(quantity,unitPrice,discount,vatRate)=>({quantity,unitPrice,discount,vatRate});
test("base 9100, VAT 10 percent, final 10010",()=>{
 assert.deepEqual(invoicePreview([line("1","9100","0","10")]),
  {base:9100,discount:0,vat:910,total:10010});
});
test("fractional rial amounts are truncated per line before aggregation",()=>{
 assert.deepEqual(invoicePreview([line("1","0.005","0","0"),line("1","0.005","0","0")]),
  {base:0,discount:0,vat:0,total:0});
});
test("discount and tax are truncated per line using decimal strings",()=>{
 assert.deepEqual(invoicePreview([line("2","50.25","5.25","10")]),
  {base:100,discount:10,vat:9,total:99});
});
test("validates malformed decimals and excessive discounts",()=>{
 assert.throws(()=>invoicePreview([line("1","123oops","0","10")]));
 assert.throws(()=>invoicePreview([line("1","100","101","10")]));
});
test("the production invoice figures apply the row discount once in final review",()=>{
 assert.deepEqual(invoicePreview([{...line("5480","527272","105454.4","10"),
  rowDiscount:"288945056"}]), {base:2889450560,discount:288945056,vat:260050550,total:2860556054});
});
test("a row discount preserves the exact rial amount when the per-unit share repeats",()=>{
 assert.deepEqual(invoicePreview([{...line("7","412778651.5","41277865.14285714","10"),
  rowDiscount:"288945056"}]), {base:2889450560,discount:288945056,vat:260050550,total:2860556054});
});
test("a row discount is truncated and checked against the row gross",()=>{
 assert.deepEqual(invoicePreview([{...line("3","3.75","0","50"),rowDiscount:"2.99"}]),
  {base:11,discount:2,vat:4,total:13});
 assert.throws(()=>invoicePreview([{...line("3","3.75","0","50"),rowDiscount:"12"}]));
});

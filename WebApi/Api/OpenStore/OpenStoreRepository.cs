using SkladEngine.ExecuteDoc;
using SP.Base;
using SP.Base.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Web;
using Tranzit_OS;
using WebApi.Api.CustomerInventory;
using WebApi.Core;

namespace WebApi.Api.OpenStore
{
    public class OpenStoreRepository : BaseRepository
    {
        private readonly Log4netLogger _log = new Log4netLogger("ErrorNotification");

        public bool ImportKagentSales(int ka_id, int area_id, DateTime last_inventory_date, int wid)
        {
            bool rezult = true;

            try
            {
                using (var sp_base = SPDatabase.SPBase())
                {
                    var _enterprise = sp_base.Kagent.FirstOrDefault(w => w.KType == 3 && w.Deleted == 0 && (w.Archived == null || w.Archived == 0) && w.EnterpriseWorker.Any(a => a.WorkerId == ka_id));

                    var ka_sales_out = sp_base.Database.SqlQuery<SalesList>(@"SELECT 
  v_Sales.ARTID 
 ,v_Sales.ARTCODE
 ,v_Sales.ARTNAME
 ,v_Sales.SESSID
 ,v_Sales.SAREAID
 ,v_Sales.SYSTEMID
 ,v_Sales.SessionStartDate
 ,m.MatId
 ,v_Sales.WORKDAYID
 ,SUM(v_Sales.AMOUNT) Amount
 ,SUM(v_Sales.TOTAL) Total
 ,AVG(v_Sales.PRICE) Price
FROM [BK_OS].[Tranzit_OS].[dbo].[v_Sales]
inner join Materials m on m.MatId = v_Sales.ARTID
inner join [BK_OS].[Tranzit_OS].[dbo].WORKDAYEND we on v_Sales.sareaid=we.sareaid and v_Sales.systemid=we.systemid and v_Sales.WORKDAYID=we.WORKDAYID
left outer join  [BK_OS].[Tranzit_OS].[dbo].SESS_EXPORT on SESS_EXPORT.SESSID = v_Sales.SESSID and SESS_EXPORT.SYSTEMID = v_Sales.SYSTEMID and SESS_EXPORT.SAREAID = v_Sales.SAREAID
WHERE SESSEND IS NOT null and  v_Sales.SAREAID = {0} AND coalesce( m.Archived,0) = 0 and SessionStartDate > {1} and  SESS_EXPORT.SYSTEMID is null and m.TypeId in (1,5,6) and v_Sales.SALESTAG = 0 and ISNULL(m.SkipSalesImport, 0) = 0
GROUP BY [v_Sales].SESSID,v_Sales.SAREAID, ARTID, ARTCODE, ARTNAME,SessionStartDate, v_Sales.[SYSTEMID], m.MatId, v_Sales.WORKDAYID", area_id, last_inventory_date).ToList();

                    foreach (var mat_sales_item in ka_sales_out.GroupBy(g => new { g.SESSID, g.SYSTEMID, g.SessionStartDate, g.SAREAID , g.WORKDAYID}).ToList())
                    {
                        // КРИТИЧНО #1: Подвійна перевірка (Double-check) перед початком створення накладної.
                        // Якщо за той час, поки виконувався перший великий SQL-запит, інший потік вже закрив цю сесію — пропускаємо її.
                        using (var tr_os_db_check = new Tranzit_OSEntities())
                        {
                            bool alreadyExported = tr_os_db_check.SESS_EXPORT.Any(e =>
                                e.SESSID == mat_sales_item.Key.SESSID &&
                                e.SYSTEMID == mat_sales_item.Key.SYSTEMID &&
                                e.SAREAID == mat_sales_item.Key.SAREAID);

                            if (alreadyExported)
                            {
                                _log.LogInfo($"Сесія SESSID:{mat_sales_item.Key.SESSID} вже була імпортована іншим потоком. Пропускаємо.");
                                continue;
                            }

                            var is_work_day_end= tr_os_db_check.v_WORKDAYEND.Where(w => w.WORKDAYID == mat_sales_item.Key.WORKDAYID && w.SYSTEMID == mat_sales_item.Key.SYSTEMID && w.SAREAID == mat_sales_item.Key.SAREAID).ToList();
                            if(!is_work_day_end.Any() || is_work_day_end.Max(m=> m.SALESCOUNT) != is_work_day_end.Sum(s=> s.RealSalesCount))
                            {
                                _log.LogInfo($"Сесія SESSID:{mat_sales_item.Key.SESSID};SYSTEMID:{mat_sales_item.Key.SYSTEMID};SAREAID:{mat_sales_item.Key.SAREAID} ще не всі продажі завантажились з каси. Пропускаємо.");
                                continue;
                            }
                        }


                        var wb = sp_base.WaybillList.Add(new WaybillList()
                        {
                            Id = Guid.NewGuid(),
                            WType = -5,
                            DefNum = 0,
                            OnDate = DateTime.Now,
                            Num = sp_base.GetDocNum("wb_write_off").FirstOrDefault(),
                            CurrId = 2,
                            OnValue = 1,
                            PersonId = ka_id,
                            WaybillMove = new WaybillMove { SourceWid = wid },
                            Nds = 0,
                            UpdatedBy = system_user_id,
                            EntId = _enterprise?.KaId,
                            AdditionalDocTypeId = 2, //Продажі
                            Reason = $"Початок змніни: {mat_sales_item.Key.SessionStartDate}, Номер каси: {mat_sales_item.Key.SYSTEMID}",
                            Notes = $"Продажі товарів за зміну по касі {mat_sales_item.Key.SYSTEMID}"
                        });

                        sp_base.SaveChanges();

                        foreach (var item in mat_sales_item.ToList())
                        {
                            var wbd = sp_base.WaybillDet.Add(new WaybillDet()
                            {
                                WbillId = wb.WbillId,
                                Num = wb.WaybillDet.Count() + 1,
                                Amount = item.Amount,
                                OnValue = wb.OnValue,
                                WId = wid,
                                Nds = wb.Nds,
                                CurrId = wb.CurrId,
                                OnDate = wb.OnDate,
                                MatId = item.MatId,
                                Price = item.Price,
                                BasePrice = item.Price
                            });
                        }
                        sp_base.SaveChanges();

                        wb.UpdatedAt = DateTime.Now;
                        sp_base.SaveChanges();

                        if (sp_base.WaybillDet.Any(a => a.WbillId == wb.WbillId))
                        {
                            try
                            {
                                using (var tr_os_db = new Tranzit_OSEntities())
                                {
                                    tr_os_db.SESS_EXPORT.Add(new SESS_EXPORT
                                    {
                                        SAREAID = mat_sales_item.Key.SAREAID,
                                        SESSID = mat_sales_item.Key.SESSID,
                                        SYSTEMID = mat_sales_item.Key.SYSTEMID,
                                        CREATED_AT = DateTime.Now
                                    });
                                    tr_os_db.SaveChanges();
                                }
                            }
                            catch (Exception ex)
                            {
                                // Перевіряємо, чи це саме помилка дубліката Primary Key (код 2627 або текст "PK_")
                                bool isDuplicate = ex.ToString().Contains("PK_SESS_EXPOTR") || ex.ToString().Contains("2627");

                                if (isDuplicate)
                                {
                                    sp_base.WaybillList.Remove(wb);
                                    sp_base.SaveChanges();

                                    _log.LogInfo($"Увага: Сесія {mat_sales_item.Key.SESSID} вже була імпортована раніше. Створену накладну {wb.WbillId} видалено.");

                                    continue; // Спокійно переходимо до наступної каси
                                }
                                else
                                {
                                    // Якщо база просто "лежить" — не видаляємо накладну, а прокидаємо помилку наверх, 
                                    // щоб весь імпорт зупинився і зафіксував Error у логах.
                                    _log.LogException(ex, $"Критична помилка доступу до бази Tranzit_OS на сесії {mat_sales_item.Key.SESSID}");
                                    throw;
                                }
                            }
                        }

                        new ExecuteWayBill().CorrectDocument(wb.WbillId, $"Корегування продажу товрів по касі { mat_sales_item.Key.SYSTEMID}", true);

                        var list = new InventoryRepository().ReservedAllosition(wb.WbillId, true);

                        if (list.Any())
                        {
                            var message = $"Продажі товарів за зміну по касі { mat_sales_item.Key.SYSTEMID} | Не всі товари зарезервовані в документі | WbillId: {wb.WbillId} | Номенклатура | {string.Join(",", list)} | Error";
                            _log.LogInfo(message);

                            rezult = false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogException(ex, $"Помилка списання товарів згідно продаж | area_id:{area_id} |");

                rezult = false;
            }

            return rezult;
        }

        public bool ImportCurrentKagentSales(int ka_id, int area_id, DateTime last_inventory_date, int wid, DateTime inventory_date)
        {
            bool rezult = true;

            try
            {
                using (var sp_base = SPDatabase.SPBase())
                {
                    var _enterprise = sp_base.Kagent.FirstOrDefault(w => w.KType == 3 && w.Deleted == 0 && (w.Archived == null || w.Archived == 0) && w.EnterpriseWorker.Any(a => a.WorkerId == ka_id));

                    var ka_sales_out = sp_base.Database.SqlQuery<SalesList>(@"SELECT 
  v_Sales.ARTID 
 ,v_Sales.ARTCODE
 ,v_Sales.ARTNAME
 ,v_Sales.SESSID
 ,v_Sales.SAREAID
 ,v_Sales.SYSTEMID
 ,v_Sales.SessionStartDate
 ,m.MatId
 ,SUM(v_Sales.AMOUNT) Amount
 ,SUM(v_Sales.TOTAL) Total
 ,AVG(v_Sales.PRICE) Price
FROM [BK_OS].[Tranzit_OS].[dbo].[v_Sales]
inner join Materials m on m.MatId = v_Sales.ARTID
left outer join  [BK_OS].[Tranzit_OS].[dbo].SESS_EXPORT on SESS_EXPORT.SESSID = v_Sales.SESSID and SESS_EXPORT.SYSTEMID = v_Sales.SYSTEMID and SESS_EXPORT.SAREAID = v_Sales.SAREAID
WHERE SESSEND IS null and  v_Sales.SAREAID = {0} AND coalesce( m.Archived,0) = 0 and SessionStartDate > {1}  and SessionStartDate < {2} and  SESS_EXPORT.SYSTEMID is null and m.TypeId in (1,5,6) and v_Sales.SALESTAG = 0 
GROUP BY [v_Sales].SESSID,v_Sales.SAREAID, ARTID, ARTCODE, ARTNAME,SessionStartDate, v_Sales.[SYSTEMID], m.MatId", area_id, last_inventory_date, inventory_date).ToList();

                    foreach (var mat_sales_item in ka_sales_out.GroupBy(g => new { g.SESSID, g.SYSTEMID, g.SessionStartDate, g.SAREAID }).ToList())
                    {
                        var wb = sp_base.WaybillList.Add(new WaybillList()
                        {
                            Id = Guid.NewGuid(),
                            WType = -5,
                            DefNum = 0,
                            OnDate = DateTime.Now,
                            Num = sp_base.GetDocNum("wb_write_off").FirstOrDefault(),
                            CurrId = 2,
                            OnValue = 1,
                            //   PersonId = DBHelper.CurrentUser.KaId,
                            WaybillMove = new WaybillMove { SourceWid = wid },
                            Nds = 0,
                            UpdatedBy = system_user_id,
                            EntId = _enterprise?.KaId,
                            AdditionalDocTypeId = 2, //Продажі
                            Reason = $"Початок змніни: {mat_sales_item.Key.SessionStartDate}, Номер каси: {mat_sales_item.Key.SYSTEMID}",
                            Notes = $"Продажі товарів за зміну по касі {mat_sales_item.Key.SYSTEMID}"
                        });

                        sp_base.SaveChanges();

                        using (var tr_os_db = new Tranzit_OSEntities())
                        {
                            tr_os_db.SESS_EXPORT.Add(new SESS_EXPORT { SAREAID = mat_sales_item.Key.SAREAID, SESSID = mat_sales_item.Key.SESSID, SYSTEMID = mat_sales_item.Key.SYSTEMID, CREATED_AT = DateTime.Now });
                            tr_os_db.SaveChanges();
                        }

                        foreach (var item in mat_sales_item.ToList())
                        {
                            var wbd = sp_base.WaybillDet.Add(new WaybillDet()
                            {
                                WbillId = wb.WbillId,
                                Num = wb.WaybillDet.Count() + 1,
                                Amount = item.Amount,
                                OnValue = wb.OnValue,
                                WId = wid,
                                Nds = wb.Nds,
                                CurrId = wb.CurrId,
                                OnDate = wb.OnDate,
                                MatId = item.MatId,
                                Price = item.Price,
                                BasePrice = item.Price
                            });
                        }

                        sp_base.SaveChanges();

                        wb.UpdatedAt = DateTime.Now;

                        sp_base.SaveChanges();

                        //  CorrectDocument(wb, wid, $"Корегування продажу товрів по касі { mat_sales_item.Key.SYSTEMID}");
                        new ExecuteWayBill().CorrectDocument(wb.WbillId, $"Корегування продажу товрів по касі { mat_sales_item.Key.SYSTEMID}", true);

                        var list = new InventoryRepository().ReservedAllosition(wb.WbillId, true);

                        if (list.Any())
                        {
                            var message = $"Продажі товарів за зміну по касі { mat_sales_item.Key.SYSTEMID} | Не всі товари зарезервовані в документі | WbillId: {wb.WbillId} | Номенклатура | {string.Join(",", list)} | Error";
                            _log.LogInfo(message);

                            rezult = false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogException(ex, $"Помилка списання товарів згідно продаж | area_id:{area_id} |");

                rezult = false;
            }

            return rezult;
        }

        public class CorrectDetList
        {
            public int MatId { get; set; }
            public decimal Amount { get; set; }
            public decimal CorrectAmount { get; set; }
            public decimal Price { get; set; }
        }

        public void CorrectDocument(WaybillList wb_write_off, int wid, string wb_notes)
        {
            using (var sp_base = SPDatabase.SPBase())
            {
                var wb_det = sp_base.Database.SqlQuery<CorrectDetList>(@"select waybilldet.MatId, waybilldet.Amount,  remaain.TotalRemain, (waybilldet.Amount - remaain.TotalRemain) CorrectAmount, waybilldet.Price
from waybilldet 
outer apply (

                                   SELECT 
		                                 coalesce( sum( ActualRemain),0 ) TotalRemain
			                              
                                        FROM PosRemains pr
										inner join waybilldet wbd on wbd.posid=pr.posid
		                                WHERE pr.matid = waybilldet.MatId
                                              and pr.ondate = (select max(ondate) from posremains where posid = pr.posid ) 
                                              and (pr.remain > 0 or Ordered > 0) and pr.wid= waybilldet.WId  and ActualRemain > 0 
											  and  wbd.OnDate <= waybilldet.OnDate ) remaain

where waybilldet.WbillId = {0} and remaain.TotalRemain < waybilldet.Amount", wb_write_off.WbillId).ToList();

                if (wb_det.Any())
                {
                    var wb_in = sp_base.WaybillList.Add(new WaybillList()
                    {
                        Id = Guid.NewGuid(),
                        WType = 5,
                        DefNum = 0,
                        OnDate = wb_write_off.OnDate.AddMinutes(-1),
                        Num = sp_base.GetDocNum("wb_write_on").FirstOrDefault(),
                        CurrId = 2,
                        OnValue = 1,
                        //   PersonId = DBHelper.CurrentUser.KaId,
                        WaybillMove = new WaybillMove { SourceWid = wid, DestWId = wid },
                        Nds = 0,
                        UpdatedBy = system_user_id,
                        EntId = wb_write_off.EntId,
                        AdditionalDocTypeId = 4, //Корегування
                        Reason = $"Документ на списання {wb_write_off.Num}",
                        Notes = wb_notes
                    });
                    sp_base.SaveChanges();

                    foreach (var item in wb_det)
                    {
                        var wbd = sp_base.WaybillDet.Add(new WaybillDet()
                        {
                            WbillId = wb_in.WbillId,
                            Num = wb_in.WaybillDet.Count() + 1,
                            Amount = item.CorrectAmount,
                            OnValue = wb_in.OnValue,
                            WId = wid,
                            Nds = wb_in.Nds,
                            CurrId = wb_in.CurrId,
                            OnDate = wb_in.OnDate,
                            MatId = item.MatId,
                            Price = item.Price,
                            BasePrice = item.Price
                        });
                    }
                    sp_base.SaveChanges();

                    sp_base.DocRels.Add(new DocRels { OriginatorId = wb_write_off.Id, RelOriginatorId = wb_in.Id });

                    wb_in.UpdatedAt = DateTime.Now;

                    sp_base.SaveChanges();


                    foreach (var det_item in sp_base.WaybillDet.Where(w => w.WbillId == wb_in.WbillId).ToList())
                    {
                        sp_base.WMatTurn.Add(new WMatTurn
                        {
                            PosId = det_item.PosId,
                            WId = det_item.WId.Value,
                            MatId = det_item.MatId,
                            OnDate = det_item.OnDate.Value,
                            TurnType = 1,
                            Amount = det_item.Amount,
                            SourceId = det_item.PosId
                        });
                    }

                    wb_in.Checked = 1;

                    sp_base.SaveChanges();
                }
            }
        }

        public void ImportKagentReturns(int ka_id, int area_id, DateTime last_inventory_date, int wid)
        {
            using (var sp_base = SPDatabase.SPBase())
            {
                var _enterprise = sp_base.Kagent.FirstOrDefault(w => w.KType == 3 && w.Deleted == 0 && (w.Archived == null || w.Archived == 0) && w.EnterpriseWorker.Any(a => a.WorkerId == ka_id));

                var ka_sales_out = sp_base.Database.SqlQuery<SalesList>(@"SELECT 
  v_ReturnSales.ARTID 
 ,v_ReturnSales.ARTCODE
 ,v_ReturnSales.ARTNAME
 ,v_ReturnSales.SESSID
 ,v_ReturnSales.SAREAID
 ,v_ReturnSales.SYSTEMID
 ,v_ReturnSales.SessionStartDate
 ,m.MatId
 ,MAX(v_ReturnSales.OnDate) OnDate
 ,SUM(v_ReturnSales.AMOUNT) Amount
 ,SUM(v_ReturnSales.TOTAL) Total
FROM [BK_OS].[Tranzit_OS].[dbo].v_ReturnSales
inner join Materials m on m.MatId = v_ReturnSales.ARTID
left outer join  [BK_OS].[Tranzit_OS].[dbo].SESS_RETURN_EXPORT on SESS_RETURN_EXPORT.SESSID = v_ReturnSales.SESSID and SESS_RETURN_EXPORT.SYSTEMID = v_ReturnSales.SYSTEMID and SESS_RETURN_EXPORT.SAREAID = v_ReturnSales.SAREAID
WHERE SESSEND IS NOT null and  v_ReturnSales.SAREAID = {0} AND coalesce( m.Archived,0) = 0 and SessionStartDate > {1} and  SESS_RETURN_EXPORT.SYSTEMID is null and m.TypeId in (1,5,6) and ISNULL(m.SkipSalesImport, 0) = 0
GROUP BY v_ReturnSales.SESSID, v_ReturnSales.SAREAID, ARTID, ARTCODE, ARTNAME, SessionStartDate, v_ReturnSales.[SYSTEMID], m.MatId", area_id, last_inventory_date).ToList();

                foreach (var mat_sales_item in ka_sales_out.GroupBy(g => new { g.SESSID, g.SYSTEMID, g.SessionStartDate, g.SAREAID }).ToList())
                {
                    var wb = sp_base.WaybillList.Add(new WaybillList()
                    {
                        Id = Guid.NewGuid(),
                        WType = 5,
                        DefNum = 0,
                        OnDate = mat_sales_item.Min(d=> d.OnDate), // DateTime.Now.AddMinutes(-1),
                        Num = sp_base.GetDocNum("wb_write_on").FirstOrDefault(),
                        CurrId = 2,
                        OnValue = 1,
                        //   PersonId = DBHelper.CurrentUser.KaId,
                        WaybillMove = new WaybillMove { SourceWid = wid, DestWId = wid },
                        Nds = 0,
                        UpdatedBy = system_user_id,
                        EntId = _enterprise?.KaId,
                        AdditionalDocTypeId = 3, //Повернення
                        Reason = $"Початок змніни: {mat_sales_item.Key.SessionStartDate}, Номер каси: {mat_sales_item.Key.SYSTEMID}",
                        Notes = $"Повернення товарів за зміну по касі {mat_sales_item.Key.SYSTEMID}"
                    });

                    sp_base.SaveChanges();

                    using (var tr_os_db = new Tranzit_OSEntities())
                    {
                        tr_os_db.SESS_RETURN_EXPORT.Add(new SESS_RETURN_EXPORT { SAREAID = mat_sales_item.Key.SAREAID, SESSID = mat_sales_item.Key.SESSID, SYSTEMID = mat_sales_item.Key.SYSTEMID, CREATED_AT = DateTime.Now });
                        tr_os_db.SaveChanges();
                    }

                    foreach (var item in mat_sales_item.ToList())
                    {
                        var wbd = sp_base.WaybillDet.Add(new WaybillDet()
                        {
                            WbillId = wb.WbillId,
                            Num = wb.WaybillDet.Count() + 1,
                            Amount = item.Amount,
                            OnValue = wb.OnValue,
                            WId = wid,
                            Nds = wb.Nds,
                            CurrId = wb.CurrId,
                            OnDate = wb.OnDate,
                            MatId = item.MatId,
                            Price = item.Total / item.Amount,
                            BasePrice = item.Total / item.Amount
                        });
                    }

                    sp_base.SaveChanges();

                    wb.UpdatedAt = DateTime.Now;

                    sp_base.SaveChanges();


                    foreach (var det_item in sp_base.WaybillDet.Where(w => w.WbillId == wb.WbillId).ToList())
                    {
                        sp_base.WMatTurn.Add(new WMatTurn
                        {
                            PosId = det_item.PosId,
                            WId = det_item.WId.Value,
                            MatId = det_item.MatId,
                            OnDate = det_item.OnDate.Value,
                            TurnType = 1,
                            Amount = det_item.Amount,
                            SourceId = det_item.PosId
                        });
                    }

                    wb.Checked = 1;

                    sp_base.SaveChanges();
                }
            }
        }

        public bool ImportKagentPayment_old()
        {
            bool rezult = true;

            using (var sp_base = SPDatabase.SPBase())
            {
                var ka_payment_out = sp_base.Database.SqlQuery<PaymentList>(@"
  SELECT sum([Price]) TotalCash, 
         CashDesks.CashId, 
         [v_Payment].SESSID, 
         [v_Payment].SessionStartDate, 
         [v_Payment].SYSTEMID,
         [v_Payment].[SAREAID],
         v_Kagent.EnterpriseId
  FROM [BK_OS].[Tranzit_OS].[dbo].[v_Payment]
  inner join CashDesks on CashDesks.KaId = v_Payment.SAREAID
  inner join v_Kagent on v_Kagent.KaId =  CashDesks.KaId 
  left outer join   [BK_OS].[Tranzit_OS].[dbo].SESS_PAYMENT_EXPORT on SESS_PAYMENT_EXPORT.SESSID = [v_Payment].SESSID and SESS_PAYMENT_EXPORT.SYSTEMID = [v_Payment].SYSTEMID and SESS_PAYMENT_EXPORT.SAREAID = [v_Payment].SAREAID
  where [SESSEND] is not null and SALESTYPE in (0,4) and SessionStartDate > GETDATE() -2 and  SESS_PAYMENT_EXPORT.SYSTEMID is null 
         and v_Kagent.[OpenStoreAreaId] is not null and v_Kagent.WId is not null and v_Kagent.PTypeId is not null and v_Kagent.KType = 4
  group by CashDesks.CashId, [v_Payment].SESSID, [v_Payment].SessionStartDate, [v_Payment].SYSTEMID, [v_Payment].[SAREAID], v_Kagent.EnterpriseId").ToList();


                foreach (var item in ka_payment_out)
                {
                    try
                    {

                        var _pd = sp_base.PayDoc.Add(new PayDoc
                        {
                            Id = Guid.NewGuid(),
                            Checked = 1,
                            DocNum = sp_base.GetDocNum("pay_doc").FirstOrDefault(),
                            OnDate = DateTime.Now,
                            Total = item.TotalCash,
                            CTypeId = 1,// За товар
                            WithNDS = 1,// З НДС
                            PTypeId = 1,// Наличкой
                            CashId = item.CashId,// Каса по умолчанию
                            CurrId = 2,
                            OnValue = 1,//Курс валютиhttps://decorshop.ua/dekor-potolka/gladkie-karnizy/p-892-2.44m-7039781/
                                        //  MPersonId = DBHelper.CurrentUser.KaId,
                            DocType = 11,//Коригування залишку
                            UpdatedBy = system_user_id,
                            EntId = item.EnterpriseId,
                            OperId = Guid.NewGuid(),
                            Reason = $"Початок змніни: {item.SessionStartDate}, Номер каси: {item.SYSTEMID}",
                            Notes = $"Продажі товарів за зміну по касі {item.SYSTEMID}",
                        });

                        sp_base.SaveChanges();
                        using (var tr_os_db = new Tranzit_OSEntities())
                        {
                            tr_os_db.SESS_PAYMENT_EXPORT.Add(new SESS_PAYMENT_EXPORT { SAREAID = item.SAREAID, SESSID = item.SESSID, SYSTEMID = item.SYSTEMID, CREATED_AT = DateTime.Now });
                            tr_os_db.SaveChanges();
                        }

                    }
                    catch (Exception ex)
                    {
                        _log.LogException(ex, $"Помилка зарахування коштів згідно продаж | area_id:{item.SAREAID} |");

                        rezult = false;
                    }
                }

            }


            return rezult;
        }


        public bool ImportKagentPayment()
        {
            bool rezult = true;

            using (var sp_base = SPDatabase.SPBase())
            {
                var ka_payment_out = sp_base.Database.SqlQuery<PaymentList>(@"
            SELECT sum([Price]) TotalCash, 
                   CashDesks.CashId, 
                   [v_Payment].SESSID, 
                   [v_Payment].SessionStartDate, 
                   [v_Payment].SYSTEMID,
                   [v_Payment].[SAREAID],
                   v_Kagent.EnterpriseId
            FROM [BK_OS].[Tranzit_OS].[dbo].[v_Payment]
            inner join CashDesks on CashDesks.KaId = v_Payment.SAREAID
            inner join v_Kagent on v_Kagent.KaId =  CashDesks.KaId 
            left outer join [BK_OS].[Tranzit_OS].[dbo].SESS_PAYMENT_EXPORT on SESS_PAYMENT_EXPORT.SESSID = [v_Payment].SESSID and SESS_PAYMENT_EXPORT.SYSTEMID = [v_Payment].SYSTEMID and SESS_PAYMENT_EXPORT.SAREAID = [v_Payment].SAREAID
            where [SESSEND] is not null and SALESTYPE in (0,4) and SessionStartDate > GETDATE() -10 and SESS_PAYMENT_EXPORT.SYSTEMID is null 
                   and v_Kagent.[OpenStoreAreaId] is not null and v_Kagent.WId is not null and v_Kagent.PTypeId is not null and v_Kagent.KType = 4
            group by CashDesks.CashId, [v_Payment].SESSID, [v_Payment].SessionStartDate, [v_Payment].SYSTEMID, [v_Payment].[SAREAID], v_Kagent.EnterpriseId").ToList();

                foreach (var item in ka_payment_out)
                {
                    // Відкриваємо транзакцію для кожної ітерації (кожного платежу)
                    using (var transaction = sp_base.Database.BeginTransaction())
                    {
                        try
                        {
                            // 1. Створюємо запис у першій базі
                            var _pd = sp_base.PayDoc.Add(new PayDoc
                            {
                                Id = Guid.NewGuid(),
                                Checked = 1,
                                DocNum = sp_base.GetDocNum("pay_doc").FirstOrDefault(),
                                OnDate = DateTime.Now,
                                Total = item.TotalCash,
                                CTypeId = 1,// За товар
                                WithNDS = 1,// З НДС
                                PTypeId = 1,// Наличкой
                                CashId = item.CashId,// Каса по умолчанию
                                CurrId = 2,
                                OnValue = 1,//Курс валюти
                                            //  MPersonId = DBHelper.CurrentUser.KaId,
                                DocType = 11,//Коригування залишку
                                UpdatedBy = system_user_id,
                                EntId = item.EnterpriseId,
                                OperId = Guid.NewGuid(),
                                Reason = $"Початок змніни: {item.SessionStartDate}, Номер каси: {item.SYSTEMID}",
                                Notes = $"Продажі товарів за зміну по касі {item.SYSTEMID}",
                            });

                            sp_base.SaveChanges();

                            // 2. Спробуємо зберегти в іншу базу
                            using (var tr_os_db = new Tranzit_OSEntities())
                            {
                                tr_os_db.SESS_PAYMENT_EXPORT.Add(new SESS_PAYMENT_EXPORT
                                {
                                    SAREAID = item.SAREAID,
                                    SESSID = item.SESSID,
                                    SYSTEMID = item.SYSTEMID,
                                    CREATED_AT = DateTime.Now
                                });
                                tr_os_db.SaveChanges();
                            }

                            // Якщо дойшли сюди — помилок немає, фіксуємо зміни в sp_base
                            transaction.Commit();
                            // ОПТИМІЗАЦІЯ: Від'єднуємо об'єкт від контексту після успішного збереження.
                            // Це звільняє пам'ять і пришвидшує наступні ітерації.
                            sp_base.Entry(_pd).State = System.Data.Entity.EntityState.Detached;
                        }
                        catch (Exception ex)
                        {
                            // Якщо сталася будь-яка помилка (включаючи конект до другої бази)
                            // відкочуємо зміни в sp_base
                            transaction.Rollback();

                            _log.LogException(ex, $"Помилка транзакції | відміна збереження в SPBase | area_id:{item.SAREAID} |");
                            rezult = false;
                        }
                    }
                }
            }

            return rezult;
        }


        public class PaymentList
        {
            public decimal TotalCash { get; set; }
            public int SESSID { get; set; }
            public int CashId { get; set; }
            public DateTime SessionStartDate { get; set; }
            public int SYSTEMID { get; set; }
            public int SAREAID { get; set; }
            public int? EnterpriseId { get; set; }
        }


        public bool ImportKagentSales(Guid? id)
        {
            if (!id.HasValue)
            {
                return false;
            }

            var ka = GetOpenStoreAreaList(id).FirstOrDefault();

            ImportKagentReturns(ka.KaId, ka.OpenStoreAreaId.Value, ka.LastInventoryDate.Value, ka.WId.Value);
            var result = ImportKagentSales(ka.KaId, ka.OpenStoreAreaId.Value, ka.LastInventoryDate.Value, ka.WId.Value);

            return result;
        }

        public bool ImportCurrentKagentSales(Guid? id, DateTime InventoryDate)
        {
            if (!id.HasValue)
            {
                return false;
            }

            var ka = GetOpenStoreAreaList(id).FirstOrDefault();

            var result = ImportCurrentKagentSales(ka.KaId, ka.OpenStoreAreaId.Value, ka.LastInventoryDate.Value, ka.WId.Value, InventoryDate);

            return result;
        }

        public List<OpenStoreAreaList> GetOpenStoreAreaList(Guid? ka_id = null)
        {
            var sql = $@"
  SELECT KaId
      ,[Name]
      ,Id
      ,OpenStoreAreaId
      ,WId
	  ,LastInventoryDate
      ,KAU
  FROM v_Kagent
  where OpenStoreAreaId is not null and WId is not null and LastInventoryDate is not null {(ka_id.HasValue ? $" and Id = '{ka_id.Value}'" : "")}";

            return db.Database.SqlQuery<OpenStoreAreaList>(sql).ToList();
        }

        public decimal? GetTotalCashInCurrentSesion(Guid? ka_id)
        {
         
            var dd = db.Database.SqlQuery<decimal?>(@"
   SELECT sum([Price]) TotalCash
  FROM [BK_OS].[Tranzit_OS].[dbo].[v_Payment]
  inner join CashDesks on CashDesks.KaId = v_Payment.SAREAID
  inner join v_Kagent on v_Kagent.KaId =  CashDesks.KaId 
  left outer join   [BK_OS].[Tranzit_OS].[dbo].SESS_PAYMENT_EXPORT on SESS_PAYMENT_EXPORT.SESSID = [v_Payment].SESSID and SESS_PAYMENT_EXPORT.SYSTEMID = [v_Payment].SYSTEMID and SESS_PAYMENT_EXPORT.SAREAID = [v_Payment].SAREAID
  where [SESSEND] is null and SALESTYPE in (0,4) and SessionStartDate > GETDATE() -2 and  SESS_PAYMENT_EXPORT.SYSTEMID is null 
         and v_Kagent.[OpenStoreAreaId] is not null and v_Kagent.WId is not null and v_Kagent.PTypeId is not null and v_Kagent.KType = 4
		 and v_Kagent.Id = {0}", ka_id).FirstOrDefault();

            return dd;
        }

        public class CashInCurrentSesionView
        {
            decimal TotalCash { get; set; }
        }

    }
}
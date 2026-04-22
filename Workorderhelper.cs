using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using System;
using System.Collections.Generic;
using System.Data.SqlClient;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.Remoting.Contexts;
using System.Runtime.Remoting.Messaging;
using System.Security.Policy;
using System.ServiceModel;
using System.Text;
using System.Threading.Tasks;

namespace plugins
{
    internal class Workorderhelper
    {
        private ITracingService tracer { get; set; }
        private IOrganizationService service { get; set; }
        public Entity Target { get; set; }
        public IPluginExecutionContext context { get; set; }


        internal WorkOrderHelper(ITracingService tracer, IOrganizationService service, Entity entity, IPluginExecutionContext context)
        {
            this.tracer = tracer;
            this.service = service;
            this.Target = entity;
            this.context = context;
        }

        public void CreateWorkOrderandWorkorderlines()
        {
            try
            {
                // 1. Validate Input Parameters


                string workOrderRef = context.InputParameters["WorkOrder"]?.ToString();
                tracer.Trace($"Existing WorkOrder received: {workOrderRef}");
                //EntityReference workOrderRef = null;


                tracer.Trace("Validating input parameters");
                if (!context.InputParameters.Contains("WorkOrderstagingheader") ||
                    !context.InputParameters.Contains("WorkOrderStagingLines"))
                {
                    throw new InvalidPluginExecutionException("Required input parameters are missing.");
                }

                var headerRef = context.InputParameters["WorkOrderstagingheader"] as EntityReference;

                if (headerRef == null)
                    throw new InvalidPluginExecutionException("Header reference is null.");

                string lineIdslistString = context.InputParameters["WorkOrderStagingLines"]?.ToString();
                if (string.IsNullOrWhiteSpace(lineIdslistString))
                    throw new InvalidPluginExecutionException("No staging lines selected.");

                Guid[] lineIds = GetLinesIds(lineIdslistString, tracer);

                tracer.Trace($"HeaderId: {headerRef.Id}");
                tracer.Trace($"Line count: {lineIds.Length}");

                // 2. Retrieve Header 
                Entity header = GetWorkOrderStagingHeader(headerRef, tracer);

                // 3. Retrieve Staging Lines
                EntityCollection stagingLines = RetrieveStaingLines(lineIds, tracer, service);

                // 4. Create Work Order

                Guid workOrderId;

                if (workOrderRef != null)
                {
                    //  Use existing Work Order
                    workOrderId = Guid.Parse(workOrderRef);
                    tracer.Trace("Skipping Work Order creation. Using existing Work Order.");
                }
                else
                {
                    //  Create new Work Order
                    tracer.Trace("Creating new Work Order");
                    workOrderId = CreateWorkOrder(header, service, tracer);
                }

                // Create WorkOrder


                // create staging lines
                CreateStagingLines(stagingLines, workOrderId, service, tracer);
                //  Update Header

                //set WOTYPE on workorder
                updateWOTypeOnWorkOrder(workOrderId, header, stagingLines, service, tracer);

                //var updateHeader = new Entity("stn_workorderstagingheader", header.Id);
                //updateHeader["stn_wocreated"] = true;
                //service.Update(updateHeader);

                context.OutputParameters["Status"] = "Success";
                context.OutputParameters["Message"] = "Work Order created successfully.";

                tracer.Trace(" CreateWorkOrderAction : SUCCESS ");
            }
            catch (FaultException<OrganizationServiceFault> ex)
            {
                tracer.Trace($"Fault Error Message {ex.Message}");
                throw new InvalidPluginExecutionException(ex.ToString());
            }
            catch (TimeoutException ex)
            {
                throw new InvalidPluginExecutionException(ex.ToString());
            }
            catch (Exception ex)
            {
                tracer.Trace($"Final Error Message {ex.Message}");
                throw new InvalidPluginExecutionException(ex.ToString());
            }
            //catch (Exception ex)
            //{
            //    tracer.Trace("ERROR:");
            //    tracer.Trace(ex.ToString());

            //    context.OutputParameters["Status"] = "Failed";
            //    context.OutputParameters["Message"] = ex.Message;
            //}
        }
        public void updateWOTypeOnWorkOrder(Guid woId, Entity header, EntityCollection lines, IOrganizationService service, ITracingService tracer)
        {
            EntityReference wotypeRef = GetWorkOrderType(header, lines, service, tracer);
            if (wotypeRef == null)
            {
                tracer.Trace("Work order type reference is null");
                return;
            }
            Entity woEntity = new Entity("msdyn_workorder");
            woEntity.Id = woId;
            woEntity["msdyn_workordertype"] = wotypeRef;
            service.Update(woEntity);
            tracer.Trace("Updated WOTYpe");
        }
        public void CreateStagingLines(EntityCollection stagingLines, Guid workOrderId, IOrganizationService service, ITracingService tracer)
        {
            // 5. Create Work Order Products
            foreach (var stagingLine in stagingLines.Entities)
            {
                tracer.Trace($"Processing staging line: {stagingLine.Id}");

                var woProduct = new Entity("msdyn_workorderproduct");
                woProduct.Attributes["msdyn_workorder"] = new EntityReference("msdyn_workorder", workOrderId);

                if (stagingLine.Contains("stn_serviceterritory"))
                    woProduct.Attributes["stn_serviceterritory"] = stagingLine.GetAttributeValue<EntityReference>("stn_serviceterritory");


                if (stagingLine.Contains("stn_supplysite"))
                    woProduct.Attributes["stn_supplysite"] = stagingLine.GetAttributeValue<EntityReference>("stn_supplysite");

                if (stagingLine.Contains("stn_department") && stagingLine.Attributes["stn_department"] != null)
                    woProduct.Attributes["stn_department"] = stagingLine.GetAttributeValue<EntityReference>("stn_department");

                if (stagingLine.Contains("stn_vendor") && stagingLine.Attributes["stn_vendor"] != null)
                    woProduct.Attributes["stn_vendor"] = stagingLine.GetAttributeValue<EntityReference>("stn_vendor");

                woProduct["stn_folinestatus"] = stagingLine.GetAttributeValue<OptionSetValue>("stn_linestatus");

                //JW - cannot set msdyn_lineorder as it's an autonumber and microsoft code causes trouble
                //if (stagingLine.Contains("stn_linenumber") && stagingLine.Attributes["stn_linenumber"] != null)
                // woProduct.Attributes["msdyn_lineorder"] = stagingLine.GetAttributeValue<decimal?>("stn_linenumber");

                if (stagingLine.Contains("stn_linenumber") && stagingLine.Attributes["stn_linenumber"] != null)
                    woProduct.Attributes["stn_lineorder"] = stagingLine.GetAttributeValue<decimal?>("stn_linenumber");

                bool? preventSales = false;
                if (stagingLine.Contains("stn_itemnumber") && stagingLine.Attributes["stn_itemnumber"] != null)
                {
                    var productRef = stagingLine.GetAttributeValue<EntityReference>("stn_itemnumber");
                    tracer.Trace("Product " + productRef.Id);
                    woProduct.Attributes["msdyn_product"] = productRef;

                    //look up Product and check the stn_worequired
                    tracer.Trace("Checking WO Required on Product");
                    var product = service.Retrieve(productRef.LogicalName, productRef.Id, new ColumnSet("stn_worequired"));
                    if (product.Contains("stn_worequired"))
                    {
                        tracer.Trace($"Product WO Required: {product.GetAttributeValue<bool?>("stn_worequired")}");
                        preventSales = product.GetAttributeValue<bool?>("stn_worequired");

                        //update the Staging Line = preventSales = stn_worequired (mostly yes)
                        //CheckAndUpdateWorkOrderStagingLinePreventSales(stagingLine, preventSales);
                    }
                }
                woProduct.Attributes["stn_preventsales"] = preventSales;

                if (stagingLine.Contains("stn_name") && stagingLine.Attributes["stn_name"] != null)
                {
                    woProduct.Attributes["msdyn_description"] = stagingLine.GetAttributeValue<string>("stn_name");
                    woProduct.Attributes["msdyn_name"] = stagingLine.GetAttributeValue<string>("stn_name");
                }


                if (stagingLine.Contains("stn_quantity") && stagingLine.Attributes["stn_quantity"] != null)
                {
                    var qtyDecimal = stagingLine.GetAttributeValue<decimal?>("stn_quantity");
                    if (qtyDecimal.HasValue)
                        woProduct.Attributes["msdyn_estimatequantity"] = Convert.ToDouble(qtyDecimal.Value);
                }

                if (stagingLine.Contains("stn_actualquantity") && stagingLine.Attributes["stn_actualquantity"] != null)
                {
                    var actualQty = stagingLine.GetAttributeValue<decimal?>("stn_actualquantity");
                    if (actualQty.HasValue)
                        woProduct.Attributes["msdyn_quantity"] = Convert.ToDouble(actualQty.Value);
                }

                if (stagingLine.Contains("stn_unitprice") && stagingLine.Attributes["stn_unitprice"] != null)
                    woProduct.Attributes["msdyn_estimateunitamount"] = stagingLine.GetAttributeValue<Money>("stn_unitprice");

                if (stagingLine.Contains("stn_install") && stagingLine.Attributes["stn_install"] != null)
                    woProduct.Attributes["stn_install"] = stagingLine.GetAttributeValue<bool?>("stn_install");

                if (stagingLine.Contains("stn_modeofdelivery") && stagingLine.Attributes["stn_modeofdelivery"] != null)
                    woProduct.Attributes["stn_modeofdelivery"] = stagingLine.GetAttributeValue<EntityReference>("stn_modeofdelivery");

                if (stagingLine.Contains("stn_fosalesordernumber") && stagingLine.Attributes["stn_fosalesordernumber"] != null)
                    woProduct.Attributes["stn_fosalesordernumber"] = stagingLine.GetAttributeValue<string>("stn_fosalesordernumber");

                if (stagingLine.Contains("stn_processorstatusid") && stagingLine.Attributes["stn_processorstatusid"] != null)
                    woProduct.Attributes["stn_processorstatusid"] = stagingLine.GetAttributeValue<EntityReference>("stn_processorstatusid");

                if (stagingLine.Contains("stn_referencenumber") && stagingLine.Attributes["stn_referencenumber"] != null)
                    woProduct.Attributes["stn_referencenumber"] = stagingLine.GetAttributeValue<string>("stn_referencenumber");


                if (stagingLine.Contains("stn_fosalesorderlineid") && stagingLine.Attributes["stn_fosalesorderlineid"] != null)
                    woProduct.Attributes["stn_fosalesorderlineid"] = stagingLine.GetAttributeValue<string>("stn_fosalesorderlineid");

                if (stagingLine.Contains("stn_wostagingheaderid") && stagingLine.Attributes["stn_wostagingheaderid"] != null)
                    woProduct.Attributes["stn_workorderstagingheader"] = stagingLine.GetAttributeValue<EntityReference>("stn_wostagingheaderid");


                if (stagingLine.Contains("stn_tm") && stagingLine.Attributes["stn_tm"] != null)
                    woProduct.Attributes["stn_tm"] = stagingLine.GetAttributeValue<bool?>("stn_tm");

                if (stagingLine.Contains("stn_projectid") && stagingLine.Attributes["stn_projectid"] != null)
                    woProduct.Attributes["stn_project"] = stagingLine.GetAttributeValue<EntityReference>("stn_projectid");

                if (stagingLine.Contains("stn_serialnumber") && stagingLine.Attributes["stn_serialnumber"] != null)
                    woProduct.Attributes["stn_serialnumber"] = stagingLine.GetAttributeValue<string>("stn_serialnumber");

                if (stagingLine.Contains("stn_warehouse") && stagingLine.Attributes["stn_warehouse"] != null)
                {
                    woProduct.Attributes["stn_warehouse"] = stagingLine.GetAttributeValue<EntityReference>("stn_warehouse");
                    woProduct.Attributes["msdyn_warehouse"] = stagingLine.GetAttributeValue<EntityReference>("stn_warehouse");
                }


                if (stagingLine.Contains("stn_lotnumber") && stagingLine.Attributes["stn_lotnumber"] != null)
                    woProduct.Attributes["stn_lotnumber"] = stagingLine.GetAttributeValue<string>("stn_lotnumber");

                if (stagingLine.Contains("stn_installnotes") && stagingLine.Attributes["stn_installnotes"] != null)
                    woProduct.Attributes["stn_installnotes"] = stagingLine.GetAttributeValue<string>("stn_installnotes");

                //JW - moved logic above to check stn_worequired on the related Product
                //if (stagingLine.Contains("stn_preventsales") && stagingLine.Attributes["stn_preventsales"] != null)
                //{

                //}
                //    woProduct.Attributes["stn_preventsales"] = stagingLine.GetAttributeValue<bool?>("stn_preventsales");

                EntityReference pricelistRef = GetdefaultPricelist(service, tracer);

                woProduct.Attributes["msdyn_pricelist"] = pricelistRef;
                service.Create(woProduct);
                tracer.Trace("WOP created sucessfully");

                //if (woProduct.Contains("msdyn_workordertype") && .Attributes["msdyn_workordertype"] != null)
                //    workOrder.Attributes["msdyn_workorder"] = woProduct.GetAttributeValue<EntityReference>("msdyn_workordertype");stn_projectid

                bool? woslPreventSales = stagingLine.GetAttributeValue<bool?>("stn_preventsales");


                var updateLine = new Entity("stn_workorderstaginglines", stagingLine.Id);
                updateLine["stn_wocreated"] = true;
                if (woslPreventSales != null && woslPreventSales != preventSales)
                {
                    tracer.Trace($"Updating PreventSales on WOSL to {preventSales}");
                    updateLine["stn_preventsales"] = preventSales;
                }

                service.Update(updateLine);
                tracer.Trace("updated staging line");

            }

        }
        public EntityReference GetdefaultPricelist(IOrganizationService service, ITracingService tracer)
        {
            EntityReference pricelistRef = null;

            QueryExpression query = new QueryExpression("pricelevel");
            query.ColumnSet = new ColumnSet("pricelevelid", "name");
            query.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0); // Active

            EntityCollection priceLists = service.RetrieveMultiple(query);

            if (priceLists.Entities.Count > 0)
            {
                pricelistRef = priceLists.Entities[0].ToEntityReference();
                tracer.Trace($"pricelist exists -{pricelistRef.Id}");
            }

            return pricelistRef;
        }
        public EntityReference GetWorkOrderType(Entity stagingHeader, EntityCollection lines, IOrganizationService service, ITracingService tracer)
        {
            // Assume workOrderId is available
            EntityReference Wotype = null;

            foreach (var line in lines.Entities)
            {
                if (line.Contains("stn_itemnumber"))
                {
                    EntityReference productRef = line.GetAttributeValue<EntityReference>("stn_itemnumber");

                    Entity product = service.Retrieve(
                        "product",
                        productRef.Id,
                        new ColumnSet("msdyn_itemnumber")  // your product type field
                    );

                    string productCode = product.GetAttributeValue<string>("msdyn_itemnumber");

                    tracer.Trace($"Product code for line {line.Id}: {productCode}");

                    bool isValidProduct =
                 productCode == "PAINT" ||
                 productCode == "PREINSTALL" ||
                 productCode == "PNTPRE" ||
                 productCode == "INSTALL" ||
                 productCode == "ELINSTALL" ||
                 productCode == "ELSERVICE";
                    if (isValidProduct == true)
                    {
                        Wotype = GetWoTypeByproduct(productCode, service);
                        tracer.Trace($"Work Order Type retrieved for product code '{productCode}': {(Wotype != null ? Wotype.Id.ToString() : "Not Found")}");

                        break;
                    }
                }
            }

            return Wotype;
        }
        public EntityReference GetWoTypeByproduct(string productCode, IOrganizationService service)
        {
            QueryExpression query = new QueryExpression("msdyn_workordertype");
            query.ColumnSet = new ColumnSet("msdyn_workordertypeid");
            query.Criteria.AddCondition("msdyn_name", ConditionOperator.Equal, productCode);

            Entity workOrderType = service.RetrieveMultiple(query)
                                           .Entities
                                          .FirstOrDefault();
            tracer.Trace($"Work Order Type for product code '{productCode}': {(workOrderType != null ? workOrderType.Id.ToString() : "Not Found")}");

            if (workOrderType != null)
            {
                return workOrderType.ToEntityReference();
            }
            return null;
        }
        public Guid CreateWorkOrder(Entity header, IOrganizationService service, ITracingService tracer)
        {
            Entity workOrder = new Entity("msdyn_workorder");

            var customer = header.GetAttributeValue<EntityReference>("stn_customerid");
            if (customer != null)
                workOrder.Attributes["msdyn_serviceaccount"] = customer;
            else
                tracer.Trace("stn_customerid is NULL");
            workOrder.Attributes["stn_workorderstagingheaderid"] = header.ToEntityReference();
            var territory = header.GetAttributeValue<EntityReference>("stn_serviceterritory");
            if (territory != null)
                workOrder.Attributes["msdyn_serviceterritory"] = territory;

            if (header.Contains("stn_name") && header.Attributes["stn_name"] != null)
                workOrder.Attributes["stn_fosalesordernumber"] = header.GetAttributeValue<string>("stn_name");

            if (header.Contains("stn_requestedshipdate") && header.Attributes["stn_requestedshipdate"] != null)
                workOrder.Attributes["stn_requesteddeliverydate"] = header.GetAttributeValue<DateTime?>("stn_requestedshipdate");

            if (header.Contains("stn_projectid") && header.Attributes["stn_projectid"] != null)
                workOrder.Attributes["stn_projectid"] = header.GetAttributeValue<EntityReference>("stn_projectid");

            if (header.Contains("stn_department") && header.Attributes["stn_department"] != null)
                workOrder.Attributes["stn_departmentid"] = header.GetAttributeValue<EntityReference>("stn_department");

            if (header.Contains("stn_saleschannel") && header.Attributes["stn_saleschannel"] != null)
                workOrder.Attributes["stn_saleschannel"] = header.GetAttributeValue<OptionSetValue>("stn_saleschannel");

            if (header.Contains("stn_summary") && header.Attributes["stn_summary"] != null)
                workOrder.Attributes["msdyn_workordersummary"] = header.GetAttributeValue<string>("stn_summary");

            if (header.Contains("stn_modeofdelivery") && header.Attributes["stn_modeofdelivery"] != null)
                workOrder.Attributes["stn_modeofdelivery"] = header.GetAttributeValue<EntityReference>("stn_modeofdelivery");

            if (header.Contains("stn_activitynumber") && header.Attributes["stn_activitynumber"] != null)
                workOrder.Attributes["stn_activitynumber"] = header.GetAttributeValue<string>("stn_activitynumber");

            if (header.Contains("stn_installnotes") && header.Attributes["stn_installnotes"] != null)
                workOrder.Attributes["stn_installnotes"] = header.GetAttributeValue<string>("stn_installnotes");

            if (header.Contains("stn_fosalesorderstatus") && header.Attributes["stn_fosalesorderstatus"] != null)
                workOrder.Attributes["stn_fosalesorderstatus"] = header.GetAttributeValue<OptionSetValue>("stn_fosalesorderstatus");

            if (header.Contains("stn_contractordertype") && header.Attributes["stn_contractordertype"] != null)
                workOrder.Attributes["stn_contractordertype"] = header.GetAttributeValue<OptionSetValue>("stn_contractordertype");

            if (header.Contains("stn_laforcecredithold") && header.Attributes["stn_laforcecredithold"] != null)
                workOrder.Attributes["stn_laforcecredithold"] = header.GetAttributeValue<OptionSetValue>("stn_laforcecredithold");

            if (header.Contains("stn_prerequisiteworkorder") && header.Attributes["stn_prerequisiteworkorder"] != null)
                workOrder.Attributes["stn_prerequisiteworkorder"] = header.GetAttributeValue<bool?>("stn_prerequisiteworkorder");
            tracer.Trace($"Prerequisite Work Order: {header.GetAttributeValue<bool?>("stn_prerequisiteworkorder")}");

            workOrder.Attributes["stn_createdfromfo"] = true;

            Guid workOrderId = service.Create(workOrder);
            tracer.Trace($"Work Order created: {workOrderId}");
            var updateheader = new Entity("stn_workorderstagingheader", header.Id);
            updateheader["stn_prerequisiteworkorder"] = true;
            service.Update(updateheader);
            tracer.Trace("updated staging header");
            UpdateRelatedWorkOrders(header.Id);

            return workOrderId;


        }
        public Guid[] GetLinesIds(string lineIdsStringList, ITracingService tracer)
        {
            Guid[] lineIds = lineIdsStringList
                              .Split(',')
                               .Select(x => x.Trim().Replace("{", "").Replace("}", ""))
                              .Where(x =>
                              {
                                  if (!Guid.TryParse(x, out _))
                                  {
                                      tracer.Trace($"Invalid GUID skipped: '{x}'");
                                      return false;
                                  }
                                  return true;
                              })
                      .Select(Guid.Parse)
                                    .ToArray();

            if (!lineIds.Any())
            {
                throw new InvalidPluginExecutionException("No valid staging line IDs were provided.");
            }

            tracer.Trace($"Valid LineIds Count: {lineIds.Length}");
            return lineIds;
        }
        public EntityCollection RetrieveStaingLines(Guid[] lineIds, ITracingService tracer, IOrganizationService service)
        {
            var lineQuery = new QueryExpression("stn_workorderstaginglines")
            {
                ColumnSet = new ColumnSet(true)//Uma add only columns used
            };

            lineQuery.Criteria.AddCondition("stn_workorderstaginglinesid", ConditionOperator.In, lineIds.Cast<object>().ToArray());

            EntityCollection stagingLines = service.RetrieveMultiple(lineQuery);


            if (stagingLines == null || !stagingLines.Entities.Any())
                throw new InvalidPluginExecutionException("No valid staging lines found.");

            tracer.Trace($"Retrieved {stagingLines.Entities.Count} staging lines");
            tracer.Trace($"Staging Line IDs: {string.Join(", ", stagingLines.Entities.Select(e => e.Id))}");
            return stagingLines;
        }
        public Entity GetWorkOrderStagingHeader(EntityReference headerRef, ITracingService tracer)
        {
            var header = service.Retrieve("stn_workorderstagingheader", headerRef.Id,
                  new ColumnSet(true)); //Uma add exact columns 

            if (header == null)
                throw new InvalidPluginExecutionException("Staging header not found.");

            if (header.GetAttributeValue<bool?>("stn_wocreated") == true)
                throw new InvalidPluginExecutionException("Work Order already created.");

            return header;
        }


        public void UpdateRelatedWorkOrders(Guid headerId)
        {
            tracer.Trace("Starting UpdateRelatedWorkOrders");

            QueryExpression woQuery = new QueryExpression("msdyn_workorder")
            {
                ColumnSet = new ColumnSet("msdyn_workorderid")
            };

            woQuery.Criteria.AddCondition("stn_workorderstagingheaderid", ConditionOperator.Equal, headerId);


            woQuery.Criteria.AddCondition("msdyn_systemstatus", ConditionOperator.Equal, 690970000);

            EntityCollection workOrders = service.RetrieveMultiple(woQuery);

            tracer.Trace($"Total Work Orders found: {workOrders.Entities.Count}");

            foreach (var wo in workOrders.Entities)
            {
                Guid woId = wo.Id;

                QueryExpression lineQuery = new QueryExpression("msdyn_workorderproduct")
                {
                    ColumnSet = new ColumnSet("msdyn_product"),
                    TopCount = 1
                };

                lineQuery.Criteria.AddCondition("msdyn_workorder", ConditionOperator.Equal, woId);

                LinkEntity productLink = new LinkEntity("msdyn_workorderproduct", "product", "msdyn_product", "productid", JoinOperator.Inner);

                productLink.Columns = new ColumnSet("msdyn_itemnumber");
                productLink.EntityAlias = "prod";

                productLink.LinkCriteria.AddCondition("msdyn_itemnumber", ConditionOperator.In,
                    new object[] { "PAINT", "PREINSTALL", "PNTPRE" });

                lineQuery.LinkEntities.Add(productLink);

                EntityCollection disqualifyingLines = service.RetrieveMultiple(lineQuery);

                if (!disqualifyingLines.Entities.Any())
                {
                    Entity updateWO = new Entity("msdyn_workorder", woId);
                    updateWO["stn_prerequisiteworkorder"] = true;

                    service.Update(updateWO);

                    tracer.Trace($"Updated WO {woId}");
                }
                else
                {
                    tracer.Trace($"WO {woId} skipped (contains restricted products)");
                }
            }

            tracer.Trace("Completed UpdateRelatedWorkOrders");
        }

        private void CheckAndUpdateWorkOrderStagingLinePreventSales(Entity workOrderStagingLine, bool? preventSales)
        {
            tracer.Trace("Checking if we need to update PreventSales on WOSL");
            bool? woslPreventSales = workOrderStagingLine.GetAttributeValue<bool?>("stn_preventsales");

            if (preventSales == null)
                return;

            if (woslPreventSales != preventSales)
            {
                tracer.Trace($"Updating PreventSales on WOSL to {preventSales}");
                Entity wosl = new Entity("stn_workorderstaginglines", workOrderStagingLine.Id);
                wosl["stn_preventsales"] = preventSales;
                service.Update(wosl);
            }
        }

    }
}

using AvailabilityNotify.Data;
using Microsoft.AspNetCore.Http;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Vtex.Api.Context;
using System.Linq;
using AvailabilityNotify.Models;
using System.Net;

namespace AvailabilityNotify.Services
{
    public class VtexAPIService : IVtexAPIService
    {
        private readonly IIOServiceContext _context;
        private readonly IVtexEnvironmentVariableProvider _environmentVariableProvider;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly IHttpClientFactory _clientFactory;
        private readonly IAvailabilityRepository _availabilityRepository;
        private readonly string _applicationName;

        public VtexAPIService(IIOServiceContext context, IVtexEnvironmentVariableProvider environmentVariableProvider, IHttpContextAccessor httpContextAccessor, IHttpClientFactory clientFactory, IAvailabilityRepository availabilityRepository)
        {
            this._context = context ??
                            throw new ArgumentNullException(nameof(context));

            this._environmentVariableProvider = environmentVariableProvider ??
                                                throw new ArgumentNullException(nameof(environmentVariableProvider));

            this._httpContextAccessor = httpContextAccessor ??
                                        throw new ArgumentNullException(nameof(httpContextAccessor));

            this._clientFactory = clientFactory ??
                               throw new ArgumentNullException(nameof(clientFactory));

            this._availabilityRepository = availabilityRepository ??
                               throw new ArgumentNullException(nameof(availabilityRepository));

            this._applicationName =
                $"{this._environmentVariableProvider.ApplicationVendor}.{this._environmentVariableProvider.ApplicationName}";

            this.VerifySchema();
            this.CreateDefaultTemplate();
        }

        public async Task<InventoryBySku> ListInventoryBySku(string sku, RequestContext requestContext)
        {
            // GET https://{accountName}.{environment}.com.br/api/logistics/pvt/inventory/skus/skuId

            InventoryBySku inventoryBySku = new InventoryBySku();

            try
            {
                var request = new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = new Uri($"http://{requestContext.Account}.{Constants.ENVIRONMENT}.com.br/api/logistics/pvt/inventory/skus/{sku}")
                };

                request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
                string authToken = requestContext.AuthToken;
                if (authToken != null)
                {
                    request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
                }

                var client = _clientFactory.CreateClient();
                var response = await client.SendAsync(request);
                if (response.IsSuccessStatusCode)
                {
                    string responseContent = await response.Content.ReadAsStringAsync();
                    inventoryBySku = JsonConvert.DeserializeObject<InventoryBySku>(responseContent);
                    _context.Vtex.Logger.Debug("ListInventoryBySku", null, $"Sku '{sku}' {responseContent}");
                }
                else
                {
                    _context.Vtex.Logger.Debug("ListInventoryBySku", null, $"Sku '{sku}' [{response.StatusCode}]");
                }
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("ListInventoryBySku", null, $"Error getting inventory for sku '{sku}'", ex);
            }

            return inventoryBySku;
        }

        public async Task<ListAllWarehousesResponse[]> ListAllWarehouses()
        {
            ListAllWarehousesResponse[] listAllWarehousesResponse = null;
            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri($"http://{this._httpContextAccessor.HttpContext.Request.Headers[Constants.VTEX_ACCOUNT_HEADER_NAME]}.vtexcommercestable.com.br/api/logistics/pvt/configuration/warehouses")
            };

            request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
            string authToken = this._httpContextAccessor.HttpContext.Request.Headers[Constants.HEADER_VTEX_CREDENTIAL];
            if (authToken != null)
            {
                request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
            }

            var client = _clientFactory.CreateClient();
            var response = await client.SendAsync(request);
            string responseContent = await response.Content.ReadAsStringAsync();
            if (response.IsSuccessStatusCode)
            {
                listAllWarehousesResponse = JsonConvert.DeserializeObject<ListAllWarehousesResponse[]>(responseContent);
            }

            return listAllWarehousesResponse;
        }

        public async Task<long> GetTotalAvailableForSku(string sku, RequestContext requestContext)
        {
            long totalAvailable = 0;
            ListAllWarehousesResponse[] listAllWarehouses = await this.ListAllWarehouses();
            InventoryBySku inventoryBySku = await this.ListInventoryBySku(sku, requestContext);
            if (inventoryBySku != null && inventoryBySku.Balance != null)
            {
                try
                {
                    List<string> activeWarehouseIds = listAllWarehouses.Where(w => w.IsActive).Select(w => w.Id).ToList();
                    if (inventoryBySku.Balance.Any(i => i.HasUnlimitedQuantity && activeWarehouseIds.Contains(i.WarehouseId)))
                    {
                        totalAvailable = 1; // We only need available to be greater than zero to be in stock
                        _context.Vtex.Logger.Debug("GetTotalAvailableForSku", null, $"Sku '{sku}' Has Unlimited Quantity.");
                    }
                    else
                    {
                        long totalQuantity = inventoryBySku.Balance.Where(i => activeWarehouseIds.Contains(i.WarehouseId)).Sum(i => i.TotalQuantity);
                        long totalReseved = inventoryBySku.Balance.Where(i => activeWarehouseIds.Contains(i.WarehouseId)).Sum(i => i.ReservedQuantity);
                        totalAvailable = totalQuantity - totalReseved;
                        _context.Vtex.Logger.Debug("GetTotalAvailableForSku", null, $"Sku '{sku}' {totalQuantity} - {totalReseved} = {totalAvailable}");
                    }
                }
                catch (Exception ex)
                {
                    _context.Vtex.Logger.Error("GetTotalAvailableForSku", null, $"Error calculating total available for sku '{sku}' '{JsonConvert.SerializeObject(inventoryBySku)}'", ex);
                }
            }

            // if marketplace inventory is zero, check seller inventory
            if (totalAvailable == 0)
            {
                GetSkuContextResponse skuContextResponse = await GetSkuContext(sku, requestContext);
                if (skuContextResponse != null && skuContextResponse.SkuSellers != null)
                {
                    CartSimulationRequest cartSimulationRequest = new CartSimulationRequest
                    {
                        Items = new List<CartItem>(),
                        PostalCode = string.Empty,
                        Country = string.Empty
                    };

                    foreach (SkuSeller skuSeller in skuContextResponse.SkuSellers)
                    {
                        cartSimulationRequest.Items.Add(
                            new CartItem
                            {
                                Id = sku,
                                Quantity = 1,
                                Seller = skuSeller.SellerId
                            }
                        );
                    }

                    try
                    {
                        CartSimulationResponse cartSimulationResponse = await this.CartSimulation(cartSimulationRequest, requestContext);
                        if (cartSimulationResponse != null)
                        {
                            var availabilityItems = cartSimulationResponse.Items.Where(i => i.Availability.Equals(Constants.Availability.Available));
                            if (availabilityItems != null)
                            {
                                totalAvailable += availabilityItems.Sum(i => i.Quantity);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        _context.Vtex.Logger.Error("GetTotalAvailableForSku", null, $"Error calculating total available for sku '{sku}' from seller(s)", ex);
                    }
                }
            }

            return totalAvailable;
        }

        public async Task<bool> CreateOrUpdateTemplate(string jsonSerializedTemplate)
        {
            // POST: "http://hostname/api/template-render/pvt/templates"

            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = new Uri($"http://{this._httpContextAccessor.HttpContext.Request.Headers[Constants.VTEX_ACCOUNT_HEADER_NAME]}.{Constants.ENVIRONMENT}.com.br/api/template-render/pvt/templates"),
                Content = new StringContent(jsonSerializedTemplate, Encoding.UTF8, Constants.APPLICATION_JSON)
            };

            string authToken = this._httpContextAccessor.HttpContext.Request.Headers[Constants.HEADER_VTEX_CREDENTIAL];
            if (authToken != null)
            {
                request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
            }

            request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");

            var client = _clientFactory.CreateClient();
            var response = await client.SendAsync(request);
            string responseContent = await response.Content.ReadAsStringAsync();
            _context.Vtex.Logger.Info("Create Template", null, $"[{response.StatusCode}] {responseContent}");

            return response.IsSuccessStatusCode;
        }

        public async Task<bool> CreateOrUpdateTemplate(EmailTemplate template)
        {
            string jsonSerializedTemplate = JsonConvert.SerializeObject(template);
            if (string.IsNullOrEmpty(jsonSerializedTemplate))
            {
                return false;
            }
            else
            {
                return await this.CreateOrUpdateTemplate(jsonSerializedTemplate);
            }
        }

        public async Task<bool> TemplateExists(string templateName)
        {
            // POST: "http://hostname/api/template-render/pvt/templates"

            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri($"http://{this._httpContextAccessor.HttpContext.Request.Headers[Constants.VTEX_ACCOUNT_HEADER_NAME]}.myvtex.com/api/template-render/pvt/templates/{templateName}")
            };

            string authToken = this._httpContextAccessor.HttpContext.Request.Headers[Constants.HEADER_VTEX_CREDENTIAL];
            if (authToken != null)
            {
                request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
            }

            var client = _clientFactory.CreateClient();
            var response = await client.SendAsync(request);

            return (int)response.StatusCode == StatusCodes.Status200OK;
        }

        public async Task<string> GetDefaultTemplate(string templateName)
        {
            string templateBody = string.Empty;
            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Get,
                RequestUri = new Uri($"{Constants.GITHUB_URL}/{Constants.RESPOSITORY}/{Constants.TEMPLATE_FOLDER}/{templateName}.{Constants.TEMPLATE_FILE_EXTENSION}")
            };

            request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
            string authToken = _context.Vtex.AuthToken;
            if (authToken != null)
            {
                request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
            }

            var client = _clientFactory.CreateClient();
            var response = await client.SendAsync(request);
            string responseContent = await response.Content.ReadAsStringAsync();
            _context.Vtex.Logger.Debug("GetDefaultTemplate", "Response", $"[{response.StatusCode}] {responseContent}");
            if (response.IsSuccessStatusCode)
            {
                templateBody = responseContent;
            }
            else
            {
                _context.Vtex.Logger.Info("GetDefaultTemplate", "Response", $"[{response.StatusCode}] {responseContent} [{Constants.GITHUB_URL}/{Constants.RESPOSITORY}/{Constants.TEMPLATE_FOLDER}/{templateName}.{Constants.TEMPLATE_FILE_EXTENSION}]");
            }

            return templateBody;
        }

        public async Task<bool> VerifySchema()
        {
            return await _availabilityRepository.VerifySchema();
        }

        public async Task<bool> CreateDefaultTemplate()
        {
            bool templateExists = false;
            string templateName = Constants.DEFAULT_TEMPLATE_NAME;

            templateExists = await this.TemplateExists(templateName);
            if (!templateExists)
            {
                string templateBody = await this.GetDefaultTemplate(templateName);
                if (string.IsNullOrWhiteSpace(templateBody))
                {
                    _context.Vtex.Logger.Warn("SendEmail", "Create Template", $"Failed to Load Template {templateName}");
                }
                else
                {
                    EmailTemplate emailTemplate = JsonConvert.DeserializeObject<EmailTemplate>(templateBody);
                    emailTemplate.Templates.Email.Message = emailTemplate.Templates.Email.Message.Replace(@"\r", string.Empty);
                    emailTemplate.Templates.Email.Message = emailTemplate.Templates.Email.Message.Replace(@"\n", "\n");
                    templateExists = await this.CreateOrUpdateTemplate(emailTemplate);
                }
            }

            return templateExists;
        }

        public async Task<GetSkuSellerResponse> GetSkuSeller(string sellerId, string skuId, RequestContext requestContext)
        {
            // GET https://{accountName}.{environment}.com.br/api/catalog_system/pvt/skuseller/{sellerId}/{sellerSkuId}

            GetSkuSellerResponse skuSellerResponse = null;

            try
            {
                var request = new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = new Uri($"http://{requestContext.Account}.{Constants.ENVIRONMENT}.com.br/api/catalog_system/pvt/skuseller/{sellerId}/{skuId}")
                };

                request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
                string authToken = requestContext.AuthToken;
                if (authToken != null)
                {
                    request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
                }

                var client = _clientFactory.CreateClient();
                var response = await client.SendAsync(request);
                string responseContent = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                {
                    skuSellerResponse = JsonConvert.DeserializeObject<GetSkuSellerResponse>(responseContent);
                }
                else
                {
                    _context.Vtex.Logger.Warn("GetSkuSeller", null, $"Could not get sku for id '{skuId}' [{response.StatusCode}]");
                }
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("GetSkuSeller", null, $"Error getting sku for id '{skuId}'", ex);
            }

            return skuSellerResponse;
        }

        public async Task<GetSkuContextResponse> GetSkuContext(string skuId, RequestContext requestContext)
        {
            // GET https://{accountName}.{environment}.com.br/api/catalog_system/pvt/sku/stockkeepingunitbyid/skuId

            GetSkuContextResponse getSkuContextResponse = null;

            try
            {
                var request = new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = new Uri($"http://{requestContext.Account}.{Constants.ENVIRONMENT}.com.br/api/catalog_system/pvt/sku/stockkeepingunitbyid/{skuId}")
                };

                request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
                string authToken = requestContext.AuthToken;
                if (authToken != null)
                {
                    request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
                }

                var client = _clientFactory.CreateClient();
                var response = await client.SendAsync(request);
                string responseContent = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                {
                    getSkuContextResponse = JsonConvert.DeserializeObject<GetSkuContextResponse>(responseContent);
                }
                else
                {
                    _context.Vtex.Logger.Warn("GetSkuContext", null, $"Could not get sku for id '{skuId}' [{response.StatusCode}]");
                }
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("GetSkuContext", null, $"Error getting sku for id '{skuId}'", ex);
            }

            return getSkuContextResponse;
        }

        public async Task<bool> SendEmail(NotifyRequest notifyRequest, GetSkuContextResponse skuContext, RequestContext requestContext)
        {
            return (await this.SendEmailWithStatus(notifyRequest, skuContext, requestContext)).Success;
        }

        /* Status is the HTTP status code, or "exception" when the call itself failed. */
        private async Task<(bool Success, string Status)> SendEmailWithStatus(NotifyRequest notifyRequest, GetSkuContextResponse skuContext, RequestContext requestContext)
        {
            bool success = false;
            string status = "exception";
            string templateName = Constants.DEFAULT_TEMPLATE_NAME;

            EmailMessage emailMessage = new EmailMessage
            {
                TemplateName = templateName,
                ProviderName = requestContext.Account,
                JsonData = new JsonData
                {
                    SkuContext = skuContext,
                    NotifyRequest = notifyRequest
                }
            };

            string accountName = requestContext.Account;
            string message = JsonConvert.SerializeObject(emailMessage);

            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = new Uri($"{Constants.MAIL_SERVICE}?an={accountName}"),
                Content = new StringContent(message, Encoding.UTF8, Constants.APPLICATION_JSON)
            };

            request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
            string authToken = requestContext.AuthToken;
            if (authToken != null)
            {
                request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
            }

            HttpClient client = _clientFactory.CreateClient();
            try
            {
                HttpResponseMessage responseMessage = await client.SendAsync(request);
                string responseContent = await responseMessage.Content.ReadAsStringAsync();
                status = ((int)responseMessage.StatusCode).ToString();
                success = responseMessage.IsSuccessStatusCode;
                if (!success)
                {
                    /* Payload omitted on purpose: it carries the shopper's data and the full SKU context. */
                    string body = responseContent != null && responseContent.Length > 200 ? responseContent.Substring(0, 200) : responseContent;
                    _context.Vtex.Logger.Warn("SendEmail", null, $"Mail service refused: status={status} sku={notifyRequest.SkuId} body='{body}'");
                }

                if (responseMessage.StatusCode.Equals(HttpStatusCode.NotFound))
                {
                    _context.Vtex.Logger.Error("SendEmail", null, $"Template {templateName} not found.");
                }
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("SendEmail", null, $"Failure sending email for sku {notifyRequest.SkuId}", ex);
                success = false;  //jic
            }

            return (success, status);
        }

        public async Task<bool> AvailabilitySubscribe(string email, string sku, string name, string locale, SellerObj sellerObj)
        {

            bool success = false;
            RequestContext requestContext = new RequestContext
            {
                Account = _context.Vtex.Account,
                AuthToken = _context.Vtex.AuthToken
            };

            NotifyRequest[] requestsToNotify = await _availabilityRepository.ListRequestsForSkuId(sku, requestContext);
            if (requestsToNotify.Any(x => x.Email.Equals(email)))
            {
                return success;
            }

            NotifyRequest notifyRequest = new NotifyRequest
            {
                RequestedAt = DateTime.Now.ToUniversalTime().ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'"),
                Email = email,
                SkuId = sku,
                Name = name,
                NotificationSent = "false",
                Locale = locale,
                Seller = sellerObj
            };

            success = await _availabilityRepository.SaveNotifyRequest(notifyRequest, requestContext);

            return success;
        }

        public async Task<bool> ProcessNotification(AffiliateNotification notification)
        {
            bool success = true;
            RequestContext requestContext = new RequestContext
            {
                Account = _context.Vtex.Account,
                AuthToken = _context.Vtex.AuthToken
            };


            if (!notification.An.Equals(requestContext.Account))
            {

                GetSkuSellerResponse getSkuSellerResponse = await GetSkuSeller(notification.An, notification.IdSku, requestContext);
                if (getSkuSellerResponse != null)
                {
                    notification.IdSku = getSkuSellerResponse.StockKeepingUnitId.ToString();
                }
                else
                {
                    _context.Vtex.Logger.Warn("ProcessNotification", "AffiliateNotification", "SKU NOT FOUND");
                }
            }

            bool isActive = notification.IsActive;
            bool inventoryUpdated = notification.StockModified;
            string skuId = notification.IdSku;
            _context.Vtex.Logger.Debug("ProcessNotification", "AffiliateNotification", $"Sku:{skuId} Active?{isActive} Inventory Changed?{inventoryUpdated}");
            success = await this.ProcessNotification(requestContext, isActive, inventoryUpdated, skuId);
            if (isActive && inventoryUpdated)
            {
                MerchantSettings merchantSettings = await _availabilityRepository.GetMerchantSettings();
                if (!string.IsNullOrEmpty(merchantSettings.NotifyMarketplace))
                {
                    StringBuilder sb = new StringBuilder();
                    BroadcastNotification broadcastNotification = new BroadcastNotification
                    {
                        An = notification.An,
                        HasStockKeepingUnitRemovedFromAffiliate = notification.HasStockKeepingUnitRemovedFromAffiliate,
                        IdAffiliate = notification.IdAffiliate,
                        IsActive = notification.IsActive,
                        DateModified = notification.DateModified,
                        HasStockKeepingUnitModified = notification.HasStockKeepingUnitModified,
                        IdSku = notification.IdSku,
                        PriceModified = notification.PriceModified,
                        ProductId = notification.ProductId,
                        StockModified = notification.StockModified,
                        Version = notification.Version
                    };

                    string[] marketplaces = merchantSettings.NotifyMarketplace.Split(',');
                    foreach (string marketplace in marketplaces)
                    {
                        bool successThis = await this.ForwardNotification(broadcastNotification, marketplace, requestContext);
                        sb.AppendLine($"'{marketplace}' {successThis}");
                        success &= successThis;
                    }

                    _context.Vtex.Logger.Info("ProcessNotification", "ForwardNotification", $"Sku:{skuId}", new[] { ("accounts", sb.ToString()) });
                }
            }

            return success;
        }

        public async Task<bool> ProcessNotification(BroadcastNotification notification)
        {
            bool success = false;
            RequestContext requestContext = new RequestContext
            {
                Account = _context.Vtex.Account,
                AuthToken = _context.Vtex.AuthToken
            };

            bool isActive = notification.IsActive;
            bool inventoryUpdated = notification.StockModified;
            string skuId = notification.IdSku;
            // _context.Vtex.Logger.Debug("ProcessNotification", "BroadcastNotification", $"Sku:{skuId} Active?{isActive} Inventory Changed?{inventoryUpdated}");
            success = await this.ProcessNotification(requestContext, isActive, inventoryUpdated, skuId);
            if (isActive && inventoryUpdated)
            {
                MerchantSettings merchantSettings = await _availabilityRepository.GetMerchantSettings();
                if (!string.IsNullOrEmpty(merchantSettings.NotifyMarketplace))
                {
                    StringBuilder sb = new StringBuilder();
                    string[] marketplaces = merchantSettings.NotifyMarketplace.Split(',');
                    foreach (string marketplace in marketplaces)
                    {
                        bool successThis = await this.ForwardNotification(notification, marketplace, requestContext);
                        sb.AppendLine($"'{marketplace}' {successThis}");
                        // success &= successThis; // Ignore forwarding errors
                    }

                    _context.Vtex.Logger.Info("ProcessNotification", "ForwardNotification", $"Sku:{skuId}", new[] { ("accounts", sb.ToString()) });
                }
            }

            return success;
        }

        public async Task ProcessNotification(AllStatesNotification notification)
        {
            switch (notification.CurrentState)
            {
                case Constants.VtexOrderStatus.StartHanding:    // What state to trigger on?
                    await this.CheckUnsentNotifications();
                    break;
            }
        }

        public async Task<ShopperRecord[]> GetShopperByEmail(string email)
        {
            // GET https://{accountName}.{environment}.com.br/api/dataentities/CL/search?email=

            ShopperRecord[] shopperRecord = null;

            try
            {
                var request = new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = new Uri($"http://{this._httpContextAccessor.HttpContext.Request.Headers[Constants.VTEX_ACCOUNT_HEADER_NAME]}.{Constants.ENVIRONMENT}.com.br/api/dataentities/CL/search?email={email}")
                };

                request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
                string authToken = this._httpContextAccessor.HttpContext.Request.Headers[Constants.HEADER_VTEX_CREDENTIAL];
                if (authToken != null)
                {
                    request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
                }

                var client = _clientFactory.CreateClient();
                var response = await client.SendAsync(request);
                string responseContent = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                {
                    shopperRecord = JsonConvert.DeserializeObject<ShopperRecord[]>(responseContent);
                }
                else
                {
                    _context.Vtex.Logger.Warn("GetShopperByEmail", null, $"Shopper lookup failed [{response.StatusCode}] '{responseContent}'");
                }
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("GetShopperByEmail", null, "Error getting shopper", ex);
            }

            return shopperRecord;
        }

        public async Task<ShopperAddress[]> GetShopperAddressById(string id)
        {
            // GET https://{accountName}.{environment}.com.br/api/dataentities/AD/search?userId=&_fields=

            ShopperAddress[] shopperAddress = null;
            string searchFields = "country,postalCode";

            try
            {
                var request = new HttpRequestMessage
                {
                    Method = HttpMethod.Get,
                    RequestUri = new Uri($"http://{this._httpContextAccessor.HttpContext.Request.Headers[Constants.VTEX_ACCOUNT_HEADER_NAME]}.{Constants.ENVIRONMENT}.com.br/api/dataentities/AD/search?userId={id}&_fields={searchFields}")
                };

                request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
                string authToken = this._httpContextAccessor.HttpContext.Request.Headers[Constants.HEADER_VTEX_CREDENTIAL];
                if (authToken != null)
                {
                    request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
                }

                var client = _clientFactory.CreateClient();
                var response = await client.SendAsync(request);
                string responseContent = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                {
                    shopperAddress = JsonConvert.DeserializeObject<ShopperAddress[]>(responseContent);
                }
                else
                {
                    _context.Vtex.Logger.Warn("GetShopperAddressById", null, $"Could not find shopper '{id}'\n[{response.StatusCode}] '{responseContent}'");
                }
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("GetShopperAddressById", null, $"Error getting shopper '{id}'", ex);
            }

            return shopperAddress;
        }

        private async Task<bool> ProcessNotification(RequestContext requestContext, bool isActive, bool inventoryUpdated, string skuId)
        {
            bool success = false;
            if (isActive && inventoryUpdated)
            {
                var total = System.Diagnostics.Stopwatch.StartNew();
                MerchantSettings merchantSettings = await _availabilityRepository.GetMerchantSettings();
                NotifyRequest[] requestsToNotify = await _availabilityRepository.ListRequestsForSkuId(skuId, requestContext);
                if (requestsToNotify != null)
                {
                    var distinct = requestsToNotify.GroupBy(x => x.Email).Select(x => x.First()).ToList();
                    if (distinct != null && distinct.Any())
                    {
                        /* One summary line per run: it is what tells a re-processing loop apart from real work. */
                        var outcomes = new SortedDictionary<string, int>();
                        long shippingMs = 0;
                        long available = await GetTotalAvailableForSku(skuId, requestContext);
                        string stoppedAt = "none";
                        if (available > 0)
                        {
                            GetSkuContextResponse skuContextResponse = await GetSkuContext(skuId, requestContext);
                            if (skuContextResponse != null)
                            {
                                foreach (NotifyRequest requestToNotify in distinct)
                                {
                                    bool sendMail = true;
                                    if (merchantSettings.DoShippingSim)
                                    {
                                        var shipping = System.Diagnostics.Stopwatch.StartNew();
                                        ShippingRefusalReason reason = await this.CheckShipping(requestToNotify, requestContext);
                                        shippingMs += shipping.ElapsedMilliseconds;
                                        sendMail = reason == ShippingRefusalReason.None;
                                        if (!sendMail)
                                        {
                                            CountOutcome(outcomes, $"refused.{reason}");
                                        }
                                    }

                                    if (sendMail)
                                    {
                                        var mail = await SendEmailWithStatus(requestToNotify, skuContextResponse, requestContext);
                                        if (mail.Success)
                                        {
                                            requestToNotify.NotificationSent = "true";
                                            requestToNotify.NotificationSentAt = DateTime.Now.ToUniversalTime().ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'");
                                            bool updatedRequest = await _availabilityRepository.SaveNotifyRequest(requestToNotify, requestContext);
                                            success = updatedRequest;
                                            CountOutcome(outcomes, updatedRequest ? "sent" : "sent.saveFailed");
                                            if (!updatedRequest)
                                            {
                                                _context.Vtex.Logger.Error("ProcessNotification", null, $"Mail was sent but failed to update record {JsonConvert.SerializeObject(requestToNotify)}");
                                            }
                                        }
                                        else
                                        {
                                            CountOutcome(outcomes, $"emailFailed.{mail.Status}");
                                        }
                                    }
                                }
                            }
                            else
                            {
                                stoppedAt = "nullSkuContext";
                                _context.Vtex.Logger.Warn("ProcessNotification", null, $"Null SkuContext for skuId {skuId}");
                            }
                        }
                        else
                        {
                            stoppedAt = "noStock";
                        }

                        string outcomeText = outcomes.Count == 0 ? "-" : string.Join(",", outcomes.Select(o => $"{o.Key}={o.Value}"));
                        _context.Vtex.Logger.Info(
                            "ProcessNotification",
                            "Summary",
                            $"sku={skuId} pending={requestsToNotify.Length} distinct={distinct.Count} available={available} shippingSim={merchantSettings.DoShippingSim} stoppedAt={stoppedAt} outcomes={outcomeText} shippingMs={shippingMs} totalMs={total.ElapsedMilliseconds}");
                    }
                }
                else
                {
                    _context.Vtex.Logger.Debug("ProcessNotification", null, $"Reuest returned NULL for {skuId}");
                }
            }

            return success;
        }

        private static void CountOutcome(IDictionary<string, int> outcomes, string key)
        {
            outcomes.TryGetValue(key, out int count);
            outcomes[key] = count + 1;
        }

        public async Task<List<string>> ProcessAllRequests()
        {
            List<string> results = new List<string>();
            RequestContext requestContext = new RequestContext
            {
                Account = _context.Vtex.Account,
                AuthToken = _context.Vtex.AuthToken
            };

            NotifyRequest[] allRequests = await _availabilityRepository.ListNotifyRequests();
            if (allRequests != null && allRequests.Length > 0)
            {
                foreach (NotifyRequest requestToNotify in allRequests)
                {
                    bool sendMail = false;
                    bool updatedRecord = false;
                    string skuId = requestToNotify.SkuId;
                    if (requestToNotify.NotificationSent.Equals("true"))
                    {
                        results.Add($"{skuId} {requestToNotify.Email} Sent at {requestToNotify.NotificationSentAt}");
                    }
                    else
                    {
                        long available = await GetTotalAvailableForSku(skuId, requestContext);
                        if (available > 0)
                        {
                            bool canSend = true;
                            MerchantSettings merchantSettings = await _availabilityRepository.GetMerchantSettings();
                            if (merchantSettings.DoShippingSim)
                            {
                                canSend = await this.CanShipToShopper(requestToNotify, requestContext);
                            }

                            if (canSend)
                            {
                                GetSkuContextResponse skuContextResponse = await GetSkuContext(skuId, requestContext);
                                sendMail = await SendEmail(requestToNotify, skuContextResponse, requestContext);
                                if (sendMail)
                                {
                                    requestToNotify.NotificationSent = "true";
                                    requestToNotify.NotificationSentAt = DateTime.Now.ToUniversalTime().ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'");
                                    updatedRecord = await _availabilityRepository.SaveNotifyRequest(requestToNotify, requestContext);
                                }
                            }
                        }

                        results.Add($"{skuId} Qnty:{available} '{requestToNotify.Email}' Sent? {sendMail} Updated? {updatedRecord}");
                    }
                }
            }
            else
            {
                results.Add("No requests to notify.");
            }

            return results;
        }

        public async Task<ProcessingResult[]> ProcessUnsentRequests()
        {
            List<ProcessingResult> results = new List<ProcessingResult>();
            RequestContext requestContext = new RequestContext
            {
                Account = _context.Vtex.Account,
                AuthToken = _context.Vtex.AuthToken
            };

            NotifyRequest[] allRequests = await _availabilityRepository.ListUnsentNotifyRequests();
            if (allRequests != null && allRequests.Length > 0)
            {
                foreach (NotifyRequest requestToNotify in allRequests)
                {
                    bool sendMail = false;
                    bool updatedRecord = false;
                    string skuId = requestToNotify.SkuId;
                    long available = await GetTotalAvailableForSku(skuId, requestContext);
                    if (available > 0)
                    {
                        bool canSend = true;
                        MerchantSettings merchantSettings = await _availabilityRepository.GetMerchantSettings();
                        if (merchantSettings.DoShippingSim)
                        {
                            canSend = await this.CanShipToShopper(requestToNotify, requestContext);
                        }

                        if (canSend)
                        {
                            GetSkuContextResponse skuContextResponse = await GetSkuContext(skuId, requestContext);
                            sendMail = await SendEmail(requestToNotify, skuContextResponse, requestContext);
                            if (sendMail)
                            {
                                requestToNotify.NotificationSent = "true";
                                requestToNotify.NotificationSentAt = DateTime.Now.ToUniversalTime().ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.'fff'Z'");
                                updatedRecord = await _availabilityRepository.SaveNotifyRequest(requestToNotify, requestContext);
                            }
                        }
                    }

                    //results.Add($"{skuId} Qnty:{available} '{requestToNotify.Email}' Sent? {sendMail} Updated? {updatedRecord}");
                    ProcessingResult processingResult = new ProcessingResult
                    {
                        QuantityAvailable = available.ToString(),
                        Email = requestToNotify.Email,
                        Sent = sendMail,
                        SkuId = skuId,
                        Updated = updatedRecord
                    };

                    results.Add(processingResult);
                }
            }
            else
            {
                results.Add(new ProcessingResult());
            }

            return results.ToArray();
        }

        public async Task<bool> CanShipToShopper(NotifyRequest requestToNotify, RequestContext requestContext)
        {
            return await this.CheckShipping(requestToNotify, requestContext) == ShippingRefusalReason.None;
        }

        /* Same decision as before, but says why it refused so callers can aggregate the reasons. */
        public async Task<ShippingRefusalReason> CheckShipping(NotifyRequest requestToNotify, RequestContext requestContext)
        {
            ShopperRecord[] shopperRecord = await this.GetShopperByEmail(requestToNotify.Email);
            if (shopperRecord == null)
            {
                return ShippingRefusalReason.ShopperLookupFailed;
            }

            if (shopperRecord.Length == 0)
            {
                return ShippingRefusalReason.ShopperNotFound;
            }

            string shopperId = shopperRecord.Where(sr => string.Equals(sr.AccountName, _context.Vtex.Account)).Select(sr => sr.Id).FirstOrDefault();

            /* Flow unchanged when there is no record for this account (the lookup still runs with a null id); only the reported reason differs. */
            bool noAccountRecord = shopperId == null;
            ShopperAddress[] shopperAddresses = await this.GetShopperAddressById(shopperId);
            if (shopperAddresses == null)
            {
                return noAccountRecord ? ShippingRefusalReason.NoShopperRecordForAccount : ShippingRefusalReason.AddressLookupFailed;
            }

            if (shopperAddresses.Length == 0)
            {
                return noAccountRecord ? ShippingRefusalReason.NoShopperRecordForAccount : ShippingRefusalReason.NoAddress;
            }

            string sellerId = string.Empty;
            if (requestToNotify.Seller != null && requestToNotify.Seller.sellerId != null)
            {
                sellerId = requestToNotify.Seller.sellerId;
            }

            CartSimulationRequest cartSimulationRequest = new CartSimulationRequest
            {
                Items = new List<CartItem>
                {
                    new CartItem
                    {
                        Id = requestToNotify.SkuId,
                        Quantity = 1,
                        Seller = sellerId
                    }
                },
                PostalCode = string.Empty,
                Country = string.Empty
            };

            bool anyResponse = false;
            bool anyPostalCode = false;
            foreach (ShopperAddress shopperAddress in shopperAddresses.Distinct())
            {
                anyPostalCode |= !string.IsNullOrEmpty(shopperAddress.PostalCode);
                cartSimulationRequest.PostalCode = shopperAddress.PostalCode;
                cartSimulationRequest.Country = shopperAddress.Country;
                CartSimulationResponse cartSimulationResponse = await this.CartSimulation(cartSimulationRequest, requestContext);
                anyResponse |= cartSimulationResponse != null;
                if (cartSimulationResponse != null
                    && cartSimulationResponse.Items != null
                    && cartSimulationResponse.Items.Length > 0
                    && cartSimulationResponse.Items[0].Availability.Equals(Constants.Availability.Available))
                {
                    return ShippingRefusalReason.None;
                }
            }

            if (noAccountRecord)
            {
                return ShippingRefusalReason.NoShopperRecordForAccount;
            }

            if (!anyPostalCode)
            {
                return ShippingRefusalReason.AddressWithoutPostalCode;
            }

            return anyResponse ? ShippingRefusalReason.SimulationUnavailable : ShippingRefusalReason.SimulationFailed;
        }

        public async Task<CartSimulationResponse> CartSimulation(CartSimulationRequest cartSimulationRequest, RequestContext requestContext)
        {
            CartSimulationResponse cartSimulationResponse = null;
            string jsonSerializedData = JsonConvert.SerializeObject(cartSimulationRequest);

            try
            {
                var request = new HttpRequestMessage
                {
                    Method = HttpMethod.Post,
                    RequestUri = new Uri($"http://{this._httpContextAccessor.HttpContext.Request.Headers[Constants.VTEX_ACCOUNT_HEADER_NAME]}.{Constants.ENVIRONMENT}.com.br/api/checkout/pub/orderForms/simulation"),
                    Content = new StringContent(jsonSerializedData, Encoding.UTF8, Constants.APPLICATION_JSON)
                };

                request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");
                string authToken = requestContext.AuthToken;
                if (authToken != null)
                {
                    request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                    request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
                }

                var client = _clientFactory.CreateClient();
                var response = await client.SendAsync(request);
                string responseContent = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                {
                    cartSimulationResponse = JsonConvert.DeserializeObject<CartSimulationResponse>(responseContent);
                }
                else
                {
                    _context.Vtex.Logger.Warn("CartSimulation", null, $"[{response.StatusCode}] '{responseContent}'\n{jsonSerializedData}");
                }
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("CartSimulation", null, $"Error in Cart Simulation '{jsonSerializedData}'", ex);
            }

            return cartSimulationResponse;
        }

        public async Task<bool> ForwardNotification(BroadcastNotification notification, string accountName, RequestContext requestContext)
        {
            bool success = false;
            if (!string.IsNullOrEmpty(accountName))
            {
                accountName = accountName.Trim();
                if (_context.Vtex.Account.Equals(accountName, StringComparison.OrdinalIgnoreCase))
                {
                    _context.Vtex.Logger.Warn("ForwardNotification", null, $"Skipping self reference.  Please remove account from app settings.");
                    return true;
                }

                AffiliateNotification affiliateNotification = new AffiliateNotification
                {
                    An = notification.An,
                    HasStockKeepingUnitRemovedFromAffiliate = notification.HasStockKeepingUnitRemovedFromAffiliate,
                    IdAffiliate = notification.IdAffiliate,
                    IsActive = notification.IsActive,
                    DateModified = notification.DateModified,
                    HasStockKeepingUnitModified = notification.HasStockKeepingUnitModified,
                    IdSku = notification.IdSku,
                    PriceModified = notification.PriceModified,
                    ProductId = notification.ProductId,
                    StockModified = notification.StockModified,
                    Version = notification.Version
                };

                string jsonSerializedData = JsonConvert.SerializeObject(affiliateNotification);

                try
                {
                    var request = new HttpRequestMessage
                    {
                        Method = HttpMethod.Post,
                        //RequestUri = new Uri($"http://{accountName}.{Constants.ENVIRONMENT}.com.br/_v/availability-notify/notify"),
                        RequestUri = new Uri($"http://app.io.vtex.com/vtex.availability-notify/v{_context.Vtex.App.Major}/{accountName}/master/_v/availability-notify/notify"),
                        Content = new StringContent(jsonSerializedData, Encoding.UTF8, Constants.APPLICATION_JSON)
                    };

                    request.Headers.Add(Constants.USE_HTTPS_HEADER_NAME, "true");

                    string authToken = requestContext.AuthToken;
                    if (authToken != null)
                    {
                        request.Headers.Add(Constants.AUTHORIZATION_HEADER_NAME, authToken);
                        request.Headers.Add(Constants.VTEX_ID_HEADER_NAME, authToken);
                        request.Headers.Add(Constants.PROXY_AUTHORIZATION_HEADER_NAME, authToken);
                    }

                    var client = _clientFactory.CreateClient();
                    var response = await client.SendAsync(request);
                    string responseContent = await response.Content.ReadAsStringAsync();
                    if (response.IsSuccessStatusCode)
                    {
                        success = true;
                    }
                    else
                    {
                        _context.Vtex.Logger.Warn("ForwardNotification", null, $"[{response.StatusCode}] '{responseContent}' ", new[] { ("url", request.RequestUri.ToString()), ("Notification", jsonSerializedData) });
                    }
                }
                catch (Exception ex)
                {
                    _context.Vtex.Logger.Warn("ForwardNotification", null, $"Error forwarding request to '{accountName}' '{ex.Message}'", new[] { ("url", $"http://app.io.vtex.com/vtex.availability-notify/v{_context.Vtex.App.Major}/{accountName}/master/_v/availability-notify/notify"), ("Notification", jsonSerializedData) });
                }
            }
            else
            {
                _context.Vtex.Logger.Warn("ForwardNotification", null, "Account name is empty.");
            }

            return success;
        }

        public async Task CheckUnsentNotifications()
        {
            int windowInMinutes = 100;
            DateTime lastCheck = await _availabilityRepository.GetLastUnsentCheck();
            if (lastCheck.AddMinutes(windowInMinutes) < DateTime.Now)
            {
                ProcessingResult[] processingResults = await this.ProcessUnsentRequests();
                _context.Vtex.Logger.Info("CheckUnsentNotifications", null, JsonConvert.SerializeObject(processingResults));

                await _availabilityRepository.SetLastUnsentCheck(DateTime.Now);
            }
        }

        public async Task<NotifyRequest[]> ListNotifyRequests()
        {
            return await _availabilityRepository.ListNotifyRequests();
        }

        public async Task<ValidatedUser> ValidateUserToken(string token)
        {
            ValidatedUser validatedUser = null;
            ValidateToken validateToken = new ValidateToken
            {
                Token = token
            };

            string account = this._httpContextAccessor.HttpContext.Request.Headers[Constants.VTEX_ACCOUNT_HEADER_NAME].ToString();
            string authToken = this._httpContextAccessor.HttpContext.Request.Headers[Constants.HEADER_VTEX_CREDENTIAL];

            var jsonSerializedToken = JsonConvert.SerializeObject(validateToken);
            var request = new HttpRequestMessage
            {
                Method = HttpMethod.Post,
                RequestUri = new Uri($"http://{account}.vtexcommercestable.com.br/api/vtexid/credential/validate"),
                Content = new StringContent(jsonSerializedToken, Encoding.UTF8, Constants.APPLICATION_JSON)
            };

            if (authToken != null)
            {
                request.Headers.TryAddWithoutValidation(Constants.AUTHORIZATION_HEADER_NAME, authToken);
            }

            var client = _clientFactory.CreateClient();

            try
            {
                var response = await client.SendAsync(request);
                string responseContent = await response.Content.ReadAsStringAsync();
                //_context.Vtex.Logger.Info("ValidateUserToken", null, $"[{response.StatusCode}] {responseContent}");
                if (response.IsSuccessStatusCode)
                {
                    validatedUser = JsonConvert.DeserializeObject<ValidatedUser>(responseContent);
                }
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("ValidateUserToken", null, $"Error validating user token", ex);
            }

            return validatedUser;
        }

        public async Task<HttpStatusCode> IsValidAuthUser()
        {
            string account = this._httpContextAccessor.HttpContext.Request.Headers[Constants.VTEX_ACCOUNT_HEADER_NAME].ToString();

            if (string.IsNullOrEmpty(_context.Vtex.AdminUserAuthToken))
            {
                _context.Vtex.Logger.Warn("IsValidAuthUser", null, $"AdminUserAuthToken is empty (account='{account}')");

                return HttpStatusCode.Unauthorized;
            }

            ValidatedUser validatedUser = null;

            try
            {
                validatedUser = await ValidateUserToken(_context.Vtex.AdminUserAuthToken);
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("IsValidAuthUser", null, "Error fetching user", ex);

                return HttpStatusCode.BadRequest;
            }

            bool hasAdminPermission = validatedUser != null &&
                     "Success".Equals(validatedUser.AuthStatus, StringComparison.OrdinalIgnoreCase) &&
                     "admin".Equals(validatedUser.Audience, StringComparison.OrdinalIgnoreCase);

            if (!hasAdminPermission)
            {
                _context.Vtex.Logger.Warn("IsValidAuthUser", null, $"User Does Not Have Permission (account='{account}', user='{validatedUser?.User}', authStatus='{validatedUser?.AuthStatus}', audience='{validatedUser?.Audience}')");

                return HttpStatusCode.Forbidden;
            }

            LicenseManagerAccessResult lmResult = await HasLicenseManagerResourceAsync(account, _context.Vtex.AdminUserAuthToken, Constants.REQUIRED_LM_RESOURCE_CODE);

            if (lmResult == LicenseManagerAccessResult.Error)
            {
                _context.Vtex.Logger.Warn("IsValidAuthUser", null, $"Could not determine LM resource '{Constants.REQUIRED_LM_RESOURCE_CODE}' for user '{validatedUser.User}' (account='{account}')");

                return HttpStatusCode.ServiceUnavailable;
            }

            if (lmResult == LicenseManagerAccessResult.Denied)
            {
                _context.Vtex.Logger.Warn("IsValidAuthUser", null, $"User '{validatedUser.User}' does not have required LM resource '{Constants.REQUIRED_LM_RESOURCE_CODE}' (account='{account}')");

                return HttpStatusCode.Forbidden;
            }

            _context.Vtex.Logger.Info("IsValidAuthUser", null, $"User '{validatedUser.User}' authorized (account='{account}')");

            return HttpStatusCode.OK;
        }

        private enum LicenseManagerAccessResult
        {
            Granted,
            Denied,
            Error
        }

        private async Task<LicenseManagerAccessResult> HasLicenseManagerResourceAsync(string account, string adminUserAuthToken, string resourceCode)
        {
            if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(adminUserAuthToken))
            {
                _context.Vtex.Logger.Warn("HasLicenseManagerResourceAsync", null, $"Missing account or admin token (account='{account}', hasToken={!string.IsNullOrWhiteSpace(adminUserAuthToken)})");

                return LicenseManagerAccessResult.Error;
            }

            string appCredential = this._httpContextAccessor.HttpContext.Request.Headers[Constants.HEADER_VTEX_CREDENTIAL];

            var uri = new Uri($"http://{account}.{Constants.ENVIRONMENT}.com.br/api/license-manager/resources/{Uri.EscapeDataString(resourceCode)}/access");
            var request = new HttpRequestMessage(HttpMethod.Get, uri);

            // Proxy-Authorization carries the app's own credential, which is what the IO
            // outbound proxy / router authorizes the call against (mirrors node-vtex-api's
            // ExternalClient). VtexIdclientAutCookie carries the admin user's token, which is
            // the identity License Manager evaluates the resource against. Sending the app
            // credential as Authorization instead would let the router resolve the app as the
            // current user, checking the wrong identity's permissions.
            request.Headers.TryAddWithoutValidation(Constants.VTEX_ID_HEADER_NAME, adminUserAuthToken);

            if (!string.IsNullOrWhiteSpace(appCredential))
            {
                request.Headers.TryAddWithoutValidation(Constants.PROXY_AUTHORIZATION_HEADER_NAME, appCredential);
            }

            request.Headers.TryAddWithoutValidation(Constants.USE_HTTPS_HEADER_NAME, "true");
            request.Headers.TryAddWithoutValidation(Constants.ACCEPT, Constants.APPLICATION_JSON);

            try
            {
                var client = _clientFactory.CreateClient();
                var response = await client.SendAsync(request);

                // CheckAccessInResourceKeyNew (License Manager) signals the decision purely
                // through the status code: 2xx granted, 403 denied - that is its whole
                // contract, so it is the only status treated as a real decision. Anything
                // else (429/5xx/an unexpected code, or a rejection from the IO router itself,
                // e.g. source "Vtex.Kube.Router", which means the call never reached License
                // Manager at all) is an LM/infra problem, not evidence the user lacks the
                // resource, so it must not be reported to the caller as a denial.
                if (response.IsSuccessStatusCode)
                {
                    return LicenseManagerAccessResult.Granted;
                }

                string body = (await response.Content.ReadAsStringAsync()).Trim();

                if (response.StatusCode == HttpStatusCode.Forbidden)
                {
                    _context.Vtex.Logger.Warn("HasLicenseManagerResourceAsync", null, $"License Manager denied resource '{resourceCode}' on account '{account}': '{body}'");

                    return LicenseManagerAccessResult.Denied;
                }

                _context.Vtex.Logger.Warn("HasLicenseManagerResourceAsync", null, $"License Manager returned unexpected status [{(int)response.StatusCode}] for resource '{resourceCode}' on account '{account}': '{body}'");

                return LicenseManagerAccessResult.Error;
            }
            catch (Exception ex)
            {
                _context.Vtex.Logger.Error("HasLicenseManagerResourceAsync", null, $"Error checking License Manager resource '{resourceCode}' on account '{account}'", ex);
                return LicenseManagerAccessResult.Error;
            }
        }
    }
}

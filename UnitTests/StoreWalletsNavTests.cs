using System;
using System.IO;
using System.Reflection;
using BTCPayServer.Plugins.Decred.Controllers;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Decred.UnitTests;

public static class StoreWalletsNavTests
{
    static string FindViewPath()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "Plugins", "Decred", "Views", "Shared", "Decred",
                "StoreWalletsNavDecredExtension.cshtml");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate StoreWalletsNavDecredExtension.cshtml");
    }

    [UnitTest]
    public static void StoreWalletsNav_UsesTagHelpersInsteadOfHardcodedRootRelativeHref()
    {
        var viewContent = File.ReadAllText(FindViewPath());

        Assert.False(viewContent.Contains("href=\"/stores/"),
            "StoreWalletsNavDecredExtension.cshtml must not hardcode root-relative href=\"/stores/...\" (breaks BTCPAY_ROOTPATH)");
        Assert.Contains("asp-controller=\"DecredLikeStore\"", viewContent);
        Assert.Contains("asp-action=\"GetStoreDecredLikePaymentMethod\"", viewContent);
        Assert.Contains("asp-route-storeId=\"@Model.Store.Id\"", viewContent);
        Assert.Contains("asp-route-cryptoCode=\"DCR\"", viewContent);

        // Verify the referenced controller action exists with [HttpGet("")].
        var action = typeof(DecredLikeStoreController).GetMethod("GetStoreDecredLikePaymentMethod");
        Assert.NotNull(action);
        var httpGet = action.GetCustomAttribute<HttpGetAttribute>();
        Assert.NotNull(httpGet);

        // Verify sidebar nav checks configuration, active state, and enabled status dot.
        Assert.Contains("DecredLikeConfigurationItems.ContainsKey(\"DCR\")", viewContent);
        Assert.Contains("btcpay-status--", viewContent);
        Assert.Contains("isActive ? \"active\" : \"\"", viewContent);
    }

    [UnitTest]
    public static void ViewDecredLikePaymentData_UsesInvoiceDetailsModelAndMarksReplacedPayments()
    {
        var navPath = FindViewPath();
        var viewPath = Path.Combine(Path.GetDirectoryName(navPath)!, "ViewDecredLikePaymentData.cshtml");
        var content = File.ReadAllText(viewPath);

        Assert.Contains("@model InvoiceDetailsModel", content);
        Assert.False(content.Contains("Model as IEnumerable<PaymentEntity>"),
            "ViewDecredLikePaymentData must bind InvoiceDetailsModel, not IEnumerable<PaymentEntity>");
        Assert.Contains("Model.Payments", content);
        Assert.Contains("Replaced", content);
        Assert.Contains("vc:truncate-center", content);
    }
}

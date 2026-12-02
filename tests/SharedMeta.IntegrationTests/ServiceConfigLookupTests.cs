using SharedMeta.Core;
using Xunit;

namespace SharedMeta.IntegrationTests;

public class ServiceConfigLookupTests
{
    private class ShopConfig { }
    private sealed class VipShopConfig : ShopConfig { }

    [Fact]
    public void Find_PrefersTheExactType_OverAnEarlierDerivedOne()
    {
        // One state, two services: the derived config's service happens to be registered first.
        var vip = new VipShopConfig();
        var shop = new ShopConfig();
        var configs = new object[] { vip, shop };

        Assert.Same(shop, ServiceConfigLookup.Find<ShopConfig>(configs));
        Assert.Same(vip, ServiceConfigLookup.Find<VipShopConfig>(configs));
        Assert.Same(vip, ServiceConfigLookup.Find<ShopConfig>(new object[] { vip }));   // only a derived one: still served
    }
}

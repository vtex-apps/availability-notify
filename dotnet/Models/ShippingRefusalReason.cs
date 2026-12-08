namespace AvailabilityNotify.Models
{
    /* Why a back-in-stock email was not sent after the shipping check. */
    public enum ShippingRefusalReason
    {
        None = 0,
        ShopperLookupFailed,
        ShopperNotFound,
        NoShopperRecordForAccount,
        AddressLookupFailed,
        NoAddress,
        AddressWithoutPostalCode,
        SimulationFailed,
        SimulationUnavailable
    }
}

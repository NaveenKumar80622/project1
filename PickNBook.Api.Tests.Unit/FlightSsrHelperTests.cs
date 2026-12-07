using PickNBook.Api.Helpers;
using Xunit;

namespace PickNBook.Api.Tests.Unit;

public class FlightSsrHelperTests
{
    [Fact]
    public void Booking356_WithSeatAndAggregateSpecialServiceCharges_DoesNotDoubleCountAndComputes80_25Profit()
    {
        const string srdvTicketJson = """
        {
          "Response": {
            "FlightItinerary": {
              "Fare": {
                "BaseFare": 7089.00,
                "Tax": 2209.00,
                "PublishedFare": 9298.00,
                "OfferedFare": 9217.75,
                "TotalBaggageCharges": 0,
                "TotalMealCharges": 0,
                "TotalSeatCharges": 604.00,
                "TotalSpecialServiceCharges": 604.00
              }
            }
          }
        }
        """;

        decimal ssrAmount = FlightSsrHelper.ExtractSsrAmountFromSrdvJson(srdvTicketJson);
        decimal profit = FlightSsrHelper.CalculateProfit(
            customerFare: 9902.00m,
            storedNetFare: 9217.75m,
            totalPriceInr: 9902.00m,
            ssrAmount: ssrAmount,
            convenienceFee: 0m);

        Assert.Equal(604.00m, ssrAmount);
        Assert.Equal(80.25m, profit);
    }

    [Fact]
    public void ItemizedBaggageMealSeat_WithMatchingAggregateTotalSpecialServiceCharges_DoesNotDoubleCount()
    {
        const string srdvJson = """
        {
          "Response": {
            "FlightItinerary": {
              "Fare": {
                "TotalBaggageCharges": 500,
                "TotalMealCharges": 300,
                "TotalSeatCharges": 604,
                "TotalSpecialServiceCharges": 1404
              }
            }
          }
        }
        """;

        decimal ssrAmount = FlightSsrHelper.ExtractSsrAmountFromSrdvJson(srdvJson);
        Assert.Equal(1404m, ssrAmount);
    }

    [Fact]
    public void PassengerLevelSsr_WhenFareLevelZero_ExtractsFromPassengerArrays()
    {
        const string srdvJson = """
        {
          "Response": {
            "FlightItinerary": {
              "Fare": {
                "TotalBaggageCharges": 0,
                "TotalMealCharges": 0,
                "TotalSeatCharges": 0,
                "TotalSpecialServiceCharges": 0
              },
              "Passenger": [
                {
                  "SeatDynamic": [ { "Amount": 604.00 } ],
                  "MealDynamic": [ { "Price": 250.00 } ],
                  "Baggage": [ { "Price": 0 } ]
                }
              ]
            }
          }
        }
        """;

        decimal ssrAmount = FlightSsrHelper.ExtractSsrAmountFromSrdvJson(srdvJson);
        Assert.Equal(854.00m, ssrAmount);
    }

    [Fact]
    public void ExtractSsrAmountFromSnapshot_ReadsSsrAmount()
    {
        const string snapshotJson = """{"ProviderAmount":9217.75,"SsrAmount":604.00,"FinalPayableAmount":9902.00}""";
        Assert.Equal(604.00m, FlightSsrHelper.ExtractSsrAmountFromSnapshot(snapshotJson));
    }

    [Fact]
    public void CalculateProfit_WhenStoredNetFareIsZero_DoesNotSubtractSsrFromFallbackTotal()
    {
        decimal profit = FlightSsrHelper.CalculateProfit(
            customerFare: 9902.00m,
            storedNetFare: 0m,
            totalPriceInr: 9902.00m,
            ssrAmount: 604.00m,
            convenienceFee: 50.00m);

        Assert.Equal(50.00m, profit);
    }
}

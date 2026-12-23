using System.Diagnostics;
using System.Threading.Tasks;
using CsTla;

public enum Seat { Free, Sold }

// Two seats, two buyers. A seat is checked, payment is awaited, then the seat is sold.
[TlaModel(Callers = 2)]
public class Booking
{
    Seat[] seats = new Seat[2];
    int ticketsIssued;

    public async Task BookAsync([Range(0, 1)] int seat)
    {
        if (seats[seat] != Seat.Free) return;
        await TakePaymentAsync();
        seats[seat] = Seat.Sold;
        ticketsIssued++;
        Debug.Assert(ticketsIssued == SoldSeats(), "a seat was sold twice");
    }

    int SoldSeats() => (seats[0] == Seat.Sold ? 1 : 0) + (seats[1] == Seat.Sold ? 1 : 0);

    [Stub] Task TakePaymentAsync() => Task.CompletedTask;
}

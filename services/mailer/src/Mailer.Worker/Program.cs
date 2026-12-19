Console.WriteLine("Mailer.Worker host starting.");

// No worker configuration or queue implementation is present in this shell, so
// halt safely instead of attempting transport, database or network work.
Console.WriteLine("No worker configuration supplied; halting safely.");
return 0;
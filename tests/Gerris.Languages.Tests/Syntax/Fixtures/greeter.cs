using System;

namespace Demo;

// Greets people, including 😀 ones.
public class Greeter
{
    private readonly string _greeting = "Hello";

    public string Greet(string name) => $"{_greeting}, {name}!";
}

public enum Tone
{
    Formal,
    Casual,
}

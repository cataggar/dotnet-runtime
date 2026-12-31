// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// A component whose exports are declared in greeter.wit. A source generator makes the bindings:
//
//   wasmtime run -W exceptions=y -S p3,http --dir . --invoke 'greet({name: "Ada", languages: ["en", "fr"]}, 100)' corerun

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using WitBindings;

Console.WriteLine("This component is a library.");

namespace Sample.Greeter
{
    static partial class Greeter
    {
        public static async partial Task<string[]> GreetAsync(Person person, uint delayMs)
        {
            if (person.Languages.Length == 0)
            {
                throw new WitException<Problem>(new Problem.NoLanguages());
            }

            await Task.Delay((int)delayMs);
            return person.Languages.Select(language => language switch
            {
                "en" => $"Hello, {person.Name}!",
                "fr" => $"Bonjour, {person.Name} !",
                _ => throw new WitException<Problem>(new Problem.UnknownLanguage(language)),
            }).ToArray();
        }

        public static partial Task<IAsyncEnumerable<ulong>> SquaresAsync(uint count)
        {
            return Task.FromResult(Squares());

            async IAsyncEnumerable<ulong> Squares()
            {
                for (ulong i = 1; i <= count; i++)
                {
                    yield return i * i;
                    await Task.Yield();
                }
            }
        }
    }
}
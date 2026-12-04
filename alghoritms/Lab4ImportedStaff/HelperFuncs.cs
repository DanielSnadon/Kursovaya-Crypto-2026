using System;
using System.Numerics;

public static class HelperFuncs
{
    public static int Gcd(int a, int b)
    {
        if (a < 0 || b < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(b) + "/" + nameof(a));
        }

        while (b != 0)
        {
            int remainder = a % b;
            a = b;
            b = remainder;
        }

        return a;
    }

    private static BigInteger Gcd(BigInteger a, BigInteger b)
    {
        a = BigInteger.Abs(a);
        b = BigInteger.Abs(b);

        while (b != 0)
        {
            BigInteger remainder = a % b;
            a = b;
            b = remainder;
        }

        return a;
    }

    public static BigInteger ModPow(BigInteger value, BigInteger exponent, BigInteger modulus)
    {
        if (modulus <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(modulus));
        }
        if (exponent < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(exponent));
        }

        BigInteger result = 1 % modulus;
        BigInteger factor = value % modulus;

        if (factor < 0)
            factor += modulus;

        while (exponent > 0)
        {
            if (!exponent.IsEven)
                result = (result * factor) % modulus;

            factor = (factor * factor) % modulus;
            exponent >>= 1;
        }

        return result;
    }

    public static bool IsPrimitiveRoot(BigInteger g, BigInteger p, params BigInteger[] primeFactors)
    {
        if (p < 2 || g < 1 || g >= p)
            return false;

        BigInteger groupOrder = p - 1;

        foreach (BigInteger q in primeFactors)
        {
            if (ModPow(g, groupOrder / q, p) == 1)
                return false;
        }

        return true;
    }

    private static List<BigInteger> GetPrimes(BigInteger number)
    {
        var factors = new List<BigInteger>();

        for (BigInteger divisor = 2; divisor * divisor <= number; divisor++)
        {
            if (number % divisor != 0)
                continue;

            factors.Add(divisor);

            while (number % divisor == 0)
                number /= divisor;
        }

        if (number > 1)
            factors.Add(number);

        return factors;
    }

    private static bool HasPrimitiveRoots(BigInteger n)
    {
        if (n == 2 || n == 4)
            return true;

        if (n % 4 == 0)
            return false;

        BigInteger oddPart = n.IsEven ? n / 2 : n;
        return GetPrimes(oddPart).Count == 1;
    }

    private static BigInteger EulerFactorization(BigInteger n)
    {
        BigInteger count = n;

        foreach (BigInteger prime in GetPrimes(n))
        {
            count -= count / prime;
        }

        return count;
    }

    public static IEnumerable<BigInteger> FindPrimitiveRoots(BigInteger n)
    {
        if (n < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(n));
        }

        if (!HasPrimitiveRoots(n))
        {
            yield break;
        }

        BigInteger phi = EulerFactorization(n);
        var factors = GetPrimes(phi);

        for (BigInteger g = 1; g < n; g++)
        {
            if (ModPow(g, phi, n) != 1)
                continue;

            if (factors.Any(q => ModPow(g, phi / q, n) == 1))
                continue;

            BigInteger power = 1;

            for (BigInteger i = 1; i <= phi; i++)
            {
                power = (power * g) % n;

                if (Gcd(i, phi) == 1)
                    yield return power;
            }

            yield break;
        }
    }
}
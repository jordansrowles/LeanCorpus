using System.Reflection;
using System.Reflection.Emit;

namespace Rowles.NativeABI.Tool.Review;

internal static class IntegerExpression
{
    // Only a complete straight-line method with two independent loads, one operation
    // and ret. Moving loads inside a larger method could change branch targets or effects.
    internal static void Normalise(MethodBase method, MethodBody body, byte[] il)
    {
        if (method is not MethodInfo info || info.ReturnType != typeof(int) ||
            body.ExceptionHandlingClauses.Count != 0 || body.LocalVariables.Count != 0 ||
            il.Length < 4 || il[^1] != OpCodes.Ret.Value) return;

        var op = il[^2];
        if (op != OpCodes.Mul.Value && op != OpCodes.Mul_Ovf.Value && op != OpCodes.Mul_Ovf_Un.Value &&
            op != OpCodes.Add.Value && op != OpCodes.Add_Ovf.Value && op != OpCodes.Add_Ovf_Un.Value &&
            op != OpCodes.And.Value && op != OpCodes.Or.Value && op != OpCodes.Xor.Value) return;

        int Argument(byte code)
        {
            int index = code - OpCodes.Ldarg_0.Value;
            if (index is < 0 or > 3) return -1;
            if (!method.IsStatic) index--;
            var parameters = method.GetParameters();
            return index >= 0 && index < parameters.Length && parameters[index].ParameterType == typeof(int)
                ? index : -1;
        }

        int right = Argument(il[^3]);
        if (right < 0) return;
        int left = Argument(il[0]);
        if (left >= 0 && il.Length == 4 && left > right)
            (il[0], il[1]) = (il[1], il[0]);
        else if (il.Length == 4 && SmallConstant(il[0]) != null ||
                 il.Length == 5 && il[0] == OpCodes.Ldc_I4_S.Value ||
                 il.Length == 8 && il[0] == OpCodes.Ldc_I4.Value)
        {
            // The canonical order is argument then constant, retaining signedness
            // and overflow checking in the original operation.
            byte arg = il[^3];
            Array.Copy(il, 0, il, 1, il.Length - 3);
            il[0] = arg;
        }
    }

    internal static int? SmallConstant(short code) =>
        code >= OpCodes.Ldc_I4_M1.Value && code <= OpCodes.Ldc_I4_8.Value ? code - OpCodes.Ldc_I4_0.Value : null;
}

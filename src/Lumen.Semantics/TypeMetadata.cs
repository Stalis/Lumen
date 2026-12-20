namespace Lumen.Semantics;

/// <summary>Catalog of compile-time metadata properties and methods available on <c>type</c> values.</summary>
public static class TypeMetadata
{
    public static bool TryGetProperty(string name, out LumenType resultType)
    {
        switch (name)
        {
            case "name":
                resultType = LumenType.String;
                return true;
            case "isStruct":
            case "isInterface":
            case "isArray":
            case "isInteger":
            case "isFloat":
            case "isBool":
            case "isString":
            case "isErrorUnion":
                resultType = LumenType.Bool;
                return true;
            case "fieldCount":
            case "methodCount":
            case "arrayLength":
                resultType = LumenType.Usize;
                return true;
            default:
                resultType = LumenType.Error;
                return false;
        }
    }

    public static bool TryGetMethod(string name, out LumenType[] parameterTypes, out LumenType resultType)
    {
        switch (name)
        {
            case "fieldName":
            case "methodName":
                parameterTypes = [LumenType.Usize];
                resultType = LumenType.String;
                return true;
            case "fieldType":
                parameterTypes = [LumenType.Usize];
                resultType = LumenType.MetaType;
                return true;
            case "methodIsConst":
            case "methodIsStatic":
                parameterTypes = [LumenType.Usize];
                resultType = LumenType.Bool;
                return true;
            case "elementType":
            case "payloadType":
                parameterTypes = [];
                resultType = LumenType.MetaType;
                return true;
            default:
                parameterTypes = [];
                resultType = LumenType.Error;
                return false;
        }
    }
}

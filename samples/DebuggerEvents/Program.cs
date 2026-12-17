using System;
using System.Diagnostics;
using System.Globalization;

var orders = new[]
{
    (Number: "ORD-1001", Quantity: "2"),
    (Number: "ORD-1002", Quantity: "three")
};

foreach (var order in orders)
{
    var orderNumber = order.Number;
    var quantityText = order.Quantity;
    Debug.WriteLine($"受注 {orderNumber} 数量={quantityText}");
    try
    {
        var quantity = int.Parse(quantityText, CultureInfo.InvariantCulture);
        Console.WriteLine($"{orderNumber} を {quantity} 個受け付けました");
    }
    catch (FormatException cause)
    {
        Debug.WriteLine($"数量エラー {orderNumber} 数量={quantityText}"); // ブレークポイント
        throw new InvalidOperationException($"注文 {orderNumber} の数量が不正です", cause);
    }
}

Console.WriteLine("全注文の処理が完了しました");

class BmpfHeader {
  final String accountNumber;
  final String statementCycle;
  final String? accountHolder;
  final String bankCode;
  final String bankName;

  BmpfHeader({
    required this.accountNumber,
    required this.statementCycle,
    this.accountHolder,
    this.bankCode = 'BANK_MUSCAT',
    this.bankName = 'Bank Muscat',
  });

  factory BmpfHeader.fromJson(Map<String, dynamic> json) {
    return BmpfHeader(
      accountNumber: json['accountNumber']?.toString() ?? '--',
      statementCycle: json['statementCycle']?.toString() ?? '--',
      accountHolder: json['accountHolder']?.toString(),
      bankCode: json['bankCode']?.toString() ?? 'BANK_MUSCAT',
      bankName: json['bankName']?.toString() ?? 'Bank Muscat',
    );
  }
}

class BmpfTransaction {
  final String id;
  final String narration;
  final String? originalMessage;
  final double amount;
  final String direction; // DEBIT or CREDIT
  final String currency;
  final double? balance;
  final String? postDate;
  final String? valueDate;
  final bool isBalanceValid;
  final bool isDuplicate;
  final String category;
  final String? subcategory;
  final String? matchedMerchant;
  final String? counterpartyName;
  final String? accountNumberMasked;
  final String? transactionReference;
  final String? transactionTypeCode;
  final int confidence;
  final String? validationMessage;
  final String? extractionStatus;
  final String bankCode;
  final String bankName;

  BmpfTransaction({
    this.id = '',
    required this.narration,
    this.originalMessage,
    required this.amount,
    required this.direction,
    this.currency = 'OMR',
    this.balance,
    this.postDate,
    this.valueDate,
    this.isBalanceValid = true,
    this.isDuplicate = false,
    this.category = 'General',
    this.subcategory,
    this.matchedMerchant,
    this.counterpartyName,
    this.accountNumberMasked,
    this.transactionReference,
    this.transactionTypeCode,
    this.confidence = 100,
    this.validationMessage,
    this.extractionStatus,
    this.bankCode = 'BANK_MUSCAT',
    this.bankName = 'Bank Muscat',
  });

  factory BmpfTransaction.fromJson(Map<String, dynamic> json) {
    final debit = (json['debit'] as num?)?.toDouble();
    final credit = (json['credit'] as num?)?.toDouble();
    final isCredit = credit != null && credit > 0;
    final amt = (json['amount'] as num?)?.toDouble() ?? (isCredit ? credit : (debit ?? 0.0));
    final dir = (json['direction']?.toString() ?? (isCredit ? 'CREDIT' : 'DEBIT')).toUpperCase();
    final rawNarr = json['originalMessage']?.toString() ?? json['narration']?.toString() ?? json['description']?.toString();
    final cleanNarr = json['generatedDescription']?.toString() ?? json['narration']?.toString() ?? json['description']?.toString() ?? 'Transaction';

    return BmpfTransaction(
      id: json['id']?.toString() ?? json['transactionId']?.toString() ?? '',
      narration: cleanNarr,
      originalMessage: rawNarr,
      amount: amt,
      direction: dir,
      currency: json['currency']?.toString() ?? 'OMR',
      balance: (json['balance'] as num?)?.toDouble() ?? (json['balanceAfter'] as num?)?.toDouble(),
      postDate: json['postDate']?.toString() ?? json['transactionDate']?.toString(),
      valueDate: json['valueDate']?.toString(),
      isBalanceValid: json['isBalanceValid'] == true || json['isBalanceValid'] == null,
      isDuplicate: json['isDuplicate'] == true,
      category: json['category']?.toString() ?? 'General',
      subcategory: json['subcategory']?.toString(),
      matchedMerchant: json['matchedMerchant']?.toString(),
      counterpartyName: json['counterpartyName']?.toString(),
      accountNumberMasked: json['accountNumberMasked']?.toString(),
      transactionReference: json['transactionReference']?.toString(),
      transactionTypeCode: json['transactionTypeCode']?.toString(),
      confidence: (json['confidenceScore'] as num?)?.toInt() ?? (json['confidence'] as num?)?.toInt() ?? 100,
      validationMessage: json['validationMessage']?.toString(),
      extractionStatus: json['extractionStatus']?.toString(),
      bankCode: json['bankCode']?.toString() ?? 'BANK_MUSCAT',
      bankName: json['bankName']?.toString() ?? 'Bank Muscat',
    );
  }

  Map<String, dynamic> toJson() {
    return {
      if (id.isNotEmpty) 'id': id,
      'narration': originalMessage ?? narration,
      'generatedDescription': narration,
      'originalMessage': originalMessage ?? narration,
      'amount': amount,
      'direction': direction,
      'currency': currency,
      'balance': balance,
      'balanceAfter': balance,
      'postDate': postDate,
      'valueDate': valueDate,
      'transactionDate': postDate,
      'isBalanceValid': isBalanceValid,
      'isDuplicate': isDuplicate,
      'category': category,
      'subcategory': subcategory,
      'matchedMerchant': matchedMerchant,
      'counterpartyName': counterpartyName,
      'accountNumberMasked': accountNumberMasked,
      'transactionReference': transactionReference,
      'transactionTypeCode': transactionTypeCode,
      'confidence': confidence,
      'validationMessage': validationMessage,
      'extractionStatus': extractionStatus,
      'bankCode': bankCode,
      'bankName': bankName,
    };
  }
}

class BmpfParseResult {
  final BmpfHeader header;
  final List<BmpfTransaction> transactions;
  final int extractionConfidence;
  final String reconciliationStatus;
  final String bankCode;
  final String bankName;
  final Map<String, dynamic> rawJson;

  BmpfParseResult({
    required this.header,
    required this.transactions,
    required this.extractionConfidence,
    required this.reconciliationStatus,
    this.bankCode = 'BANK_MUSCAT',
    this.bankName = 'Bank Muscat',
    required this.rawJson,
  });

  static DateTime? _parseDate(String? dateStr) {
    if (dateStr == null || dateStr.trim().isEmpty) return null;
    final parsed = DateTime.tryParse(dateStr.trim());
    if (parsed != null) return parsed;
    final parts = dateStr.trim().split(RegExp(r'[/.-]'));
    if (parts.length >= 3) {
      try {
        final p0 = int.parse(parts[0]);
        final p1 = int.parse(parts[1]);
        final p2 = int.parse(parts[2].split(' ').first);
        if (p0 > 1900) {
          return DateTime(p0, p1, p2);
        } else {
          final yearFull = p2 < 100 ? (2000 + p2) : p2;
          return DateTime(yearFull, p1, p0);
        }
      } catch (_) {}
    }
    return null;
  }

  factory BmpfParseResult.fromJson(Map<String, dynamic> json) {
    final headerObj = json['header'] is Map ? json['header'] as Map<String, dynamic> : <String, dynamic>{};
    final txList = (json['transactions'] as List? ?? [])
        .map((e) => BmpfTransaction.fromJson(e as Map<String, dynamic>))
        .toList()
      ..sort((a, b) {
        final dtA = _parseDate(a.postDate ?? a.valueDate);
        final dtB = _parseDate(b.postDate ?? b.valueDate);
        if (dtA == null && dtB == null) return 0;
        if (dtA == null) return 1;
        if (dtB == null) return -1;
        return dtB.compareTo(dtA);
      });

    final bCode = json['bankCode']?.toString() ?? headerObj['bankCode']?.toString() ?? 'BANK_MUSCAT';
    final bName = json['bankName']?.toString() ?? headerObj['bankName']?.toString() ?? 'Bank Muscat';

    return BmpfParseResult(
      header: BmpfHeader.fromJson(headerObj),
      transactions: txList,
      extractionConfidence: (json['extractionConfidence'] as num?)?.toInt() ?? 100,
      reconciliationStatus: json['reconciliationStatus']?.toString() ?? 'PASS',
      bankCode: bCode,
      bankName: bName,
      rawJson: json,
    );
  }
}

class BmpfCategoryChild {
  final String id;
  final String name;
  final String? icon;
  final String? color;
  final int displayOrder;

  BmpfCategoryChild({
    required this.id,
    required this.name,
    this.icon,
    this.color,
    this.displayOrder = 1,
  });

  factory BmpfCategoryChild.fromJson(Map<String, dynamic> json) {
    return BmpfCategoryChild(
      id: json['id']?.toString() ?? '',
      name: json['name']?.toString() ?? 'Subcategory',
      icon: json['icon']?.toString(),
      color: json['color']?.toString(),
      displayOrder: (json['displayOrder'] as num?)?.toInt() ?? 1,
    );
  }
}

class BmpfCategoryNode {
  final String id;
  final String name;
  final String icon;
  final String color;
  final int displayOrder;
  final bool isEnabled;
  final List<BmpfCategoryChild> children;
  double totalAmount;
  int txnCount;
  List<BmpfTransaction> transactions;

  BmpfCategoryNode({
    required this.id,
    required this.name,
    required this.icon,
    required this.color,
    required this.displayOrder,
    required this.isEnabled,
    required this.children,
    this.totalAmount = 0.0,
    this.txnCount = 0,
    List<BmpfTransaction>? transactions,
  }) : transactions = transactions ?? [];

  factory BmpfCategoryNode.fromJson(Map<String, dynamic> json) {
    final rawChildren = json['children'] as List? ?? json['subcategories'] as List? ?? [];
    return BmpfCategoryNode(
      id: json['id']?.toString() ?? '',
      name: json['name']?.toString() ?? 'Category',
      icon: json['icon']?.toString() ?? 'tag',
      color: json['color']?.toString() ?? '#7C3AED',
      displayOrder: (json['displayOrder'] as num?)?.toInt() ?? 1,
      isEnabled: json['isEnabled'] != false,
      children: rawChildren.map((e) => BmpfCategoryChild.fromJson(e as Map<String, dynamic>)).toList(),
    );
  }
}

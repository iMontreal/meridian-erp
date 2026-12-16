namespace MeridianERP.Core.Domain;

public abstract class ErpDomainException(string message) : Exception(message);

public sealed class EntityNotFoundException(string message) : ErpDomainException(message);

public sealed class InsufficientStockException(string message) : ErpDomainException(message);

public sealed class ConcurrencyConflictException(string message) : ErpDomainException(message);

public sealed class InvalidStateTransitionException(string message) : ErpDomainException(message);

public sealed class UnbalancedJournalException(string message) : ErpDomainException(message);

public sealed class ThreeWayMatchException(string message) : ErpDomainException(message);

public sealed class ValidationException(string message) : ErpDomainException(message);

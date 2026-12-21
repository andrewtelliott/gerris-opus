; Gerris highlight queries for the javascript grammar.
(identifier) @variable
(comment) @comment
(string) @string
(template_string) @string
(escape_sequence) @string.escape
(regex) @string.special
(number) @number
[(true) (false) (null) (undefined)] @constant
[(this) (super)] @variable.builtin
(function_declaration name: (identifier) @function)
(class_declaration name: (identifier) @type)
(new_expression constructor: (identifier) @type)
(call_expression function: (identifier) @function)
(member_expression property: (property_identifier) @property)
(jsx_opening_element name: (identifier) @tag)
(jsx_closing_element name: (identifier) @tag)
(jsx_self_closing_element name: (identifier) @tag)
(jsx_attribute (property_identifier) @attribute)
["async" "await" "break" "case" "catch" "class" "const" "continue" "debugger" "default" "delete" "do" "else"
 "export" "extends" "finally" "for" "from" "function" "get" "if" "import" "in" "instanceof" "let" "new" "of"
 "return" "set" "static" "switch" "throw" "try" "typeof" "var" "void" "while" "with" "yield"] @keyword
["(" ")" "[" "]" "{" "}"] @punctuation.bracket
[";" "," "."] @punctuation.delimiter
["=" "+" "-" "*" "/" "==" "===" "!=" "!==" "<" ">" "&&" "||" "=>" "?" ":"] @operator
